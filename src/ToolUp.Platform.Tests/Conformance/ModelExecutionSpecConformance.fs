// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Conformance.ModelExecutionSpecConformance

// Certification against the external model-execution
// conformance corpus. The corpus is canonical over this
// implementation, not emitted from it, so this family can find a
// defect no in-repo fixture ever would. Its non-vacuity arm
// asserts the vector COUNT executed, and its go-red arm proves a
// mutated document fails — both because a conformance suite is
// exactly the kind of code that passes by doing nothing. An
// absent corpus is one loud failure, never a skip.

// ─── Model-execution wire-spec conformance ───────────────────────────
//
// Certifies the platform's out-of-process model-execution face
// (`ModelExecutionWire.fs` + `ModelExecutionApi`) against an
// **external, language-neutral model-execution conformance corpus** —
// a specification and fixture set that is canonical over any single
// implementation, this one included. The corpus is not authored here
// and is not vendored here; it is resolved at test time, pinned by
// digest, and every one of its vectors is executed.
//
// ── The role this face plays, stated because §2 requires it ──────────
//
// The corpus stratifies conformance by **profile**. This face is the
// surface out-of-process *submitters* call, which puts the platform on
// the **executor** side of it: it consumes submissions, queries and
// score requests, and emits receipts, outcomes, resolved vintages and
// refusals. The executor profile requires every family and — the
// obligation unique to it — requires that every `reject` vector be
// refused with the class the manifest names.
//
// The one exception is the minting rule. The specification forbids an
// executor from re-deriving a `specHash` it was handed, so the
// corresponding reject vector is a **submitter's pre-emit obligation**:
// a document a conformant submitter never emits, rather than one a
// receiver refuses. Both halves are certified here and they pull in
// opposite directions, deliberately —
// `SubmitterPreEmit.check` refuses it, `Decode.envelope` (the receiving
// path) does not, and the platform stores the hash it was handed
// byte-for-byte either way.
//
// ── The carry gaps are the point, not an embarrassment ───────────────
//
// The wire records here are not isomorphic to the specification's
// shapes, and pretending otherwise would make this harness decorative.
// Each family therefore round-trips through the real wire type plus an
// explicit **residue** — a named record of exactly the members the wire
// type does not model. The round-trip is byte-exact overall, and the
// residue is the inventory of the gap. `carryGapTests` pins the wire
// records' own field sets by reflection, so a record widened elsewhere
// fails here and its author decides deliberately whether the new field
// closes a gap.
//
// ── Corpus resolution ────────────────────────────────────────────────
//
// `TOOLUP_MODEL_EXECUTION_CORPUS` names the corpus explicitly (CI sets
// it to the checkout path). With it unset, `Corpus.locate` searches the
// enclosing directories for a corpus that **identifies itself** by its
// manifest's `specification` field — not for a path literal, so a
// corpus that is renamed or relocated needs no edit here.
//
// The search is anchored at the repository's MAIN working tree (via
// `Support.CorpusAnchor`), so a linked git worktree of a checkout that
// sits inside a wider workspace resolves the same corpus the checkout
// itself would, with no env var — and a candidate under a DIFFERENT
// working tree of this repository is never accepted, because a sibling
// worktree's transiently-present directories are some other session's
// state, not a corpus to certify against.
//
// With the env var unset and the corpus found NOT at the pin, the
// clone it sits in is asked for the pinned revision: when the clone
// contains `Pin.commit` (a clone pulled past the pin), the corpus at
// that revision is read out of the clone's own history into a scratch
// directory, certified against, and removed when the run exits; the
// run says so in one line. A clone that does not contain the pin is
// used as found, and the pin list fails by name with the remedy. The
// env var is never second-guessed: a corpus named explicitly is the
// corpus certified against.
//
// **An absent corpus is a loud failure, never a skip.** A conformance
// suite that quietly does nothing when its corpus is missing is
// indistinguishable from one that passes, and is worse than no suite at
// all because it is believed.
//
// ── Version pin + drift policy ───────────────────────────────────────
//
// The corpus is pinned two ways, because the two answer different
// questions:
//
//   * `Pin.commit` — the corpus commit this harness was verified
//     against. CI checks the corpus out at exactly this revision, so a
//     corpus commit never breaks this build by surprise. Moving it is a
//     deliberate, reviewed commit here.
//   * `Pin.manifestDigest` — SHA-256 over the corpus manifest's bytes.
//     The manifest is the corpus's authoritative enumeration (families,
//     profiles, every vector with its own digest), so this single value
//     moves whenever anything in the corpus moves. A local checkout that
//     has drifted from the pin fails immediately and by name, rather
//     than producing a subtly different certification.
//
// The corpus carries no version number that could serve instead: its
// envelope version is the *wire* version, and the wire version
// deliberately does not move for an additive change — a new fixture
// family, a new registry entry — which is precisely the class of drift
// a pin has to catch.
//
// Test-tier only: zero shipped code, and a consumer deployment is
// byte-for-byte unchanged (GP 13).

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.IO.Compression
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Expecto
open FSharp.Reflection
open ToolUp.Platform
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Support

// ─── Pins ────────────────────────────────────────────────────────────

[<RequireQualifiedAccess>]
module Pin =

    /// The corpus revision this harness is certified against. CI checks
    /// the corpus out at exactly this revision. Bumping it is a
    /// deliberate commit with a diff review — never an incidental edit.
    let commit = "de98eb837954e8cf6068b2bf541e893d10d222b8"

    /// SHA-256 over the corpus manifest's bytes. See the header: this is
    /// the value that moves whenever anything in the corpus moves.
    let manifestDigest =
        "704dcb688a54b5d69b201c2f23542be4bcfa5645608967ca658f34f6b2135974"

    /// The specification this harness certifies against, as the corpus
    /// names itself. Used to identify a corpus by content rather than by
    /// path.
    let specification = "model-execution-wire"

    /// The wire version every fixture rides at.
    let envelopeVersion = 1

    /// The profile claimed. A conformance claim without a profile is
    /// unfalsifiable, so it is asserted rather than merely written down.
    let profile = "executor"

// ─── Digests ─────────────────────────────────────────────────────────

[<RequireQualifiedAccess>]
module Digest =

    let hex (data: byte[]) =
        SHA256.HashData data |> Convert.ToHexString |> _.ToLowerInvariant()

    /// The content-address form the specification uses: the algorithm is
    /// named inside the value so a future change is a visible
    /// discontinuity rather than a silent one.
    let contentAddress (data: byte[]) = "sha256:" + hex data

// ─── Corpus location ─────────────────────────────────────────────────

[<RequireQualifiedAccess>]
module Corpus =

    let envVar = "TOOLUP_MODEL_EXECUTION_CORPUS"

    /// Directories that never contain a corpus and are expensive to walk.
    let private pruned =
        HashSet<string>(
            [
                ".git"
                ".vs"
                ".idea"
                "bin"
                "obj"
                "node_modules"
                "artifacts"
                "output"
                "dist"
                "packages"
            ],
            StringComparer.OrdinalIgnoreCase
        )

    /// Repo root derived from the running test assembly:
    /// bin/&lt;Config&gt;/net10.0/ToolUp.Platform.Tests.dll → up 5.
    let repoRoot () =
        let assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
        Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

    /// Does this directory hold the corpus manifest, and does that
    /// manifest declare itself to be the specification we certify
    /// against? Identity by content, so no path literal is load-bearing.
    let private isCorpusDir (dir: string) =
        let manifest = Path.Combine(dir, "manifest.json")

        if not (File.Exists manifest) then
            false
        else
            try
                use doc = JsonDocument.Parse(File.ReadAllBytes manifest)

                match doc.RootElement.TryGetProperty "specification" with
                | true, v -> v.ValueKind = JsonValueKind.String && v.GetString() = Pin.specification
                | _ -> false
            with _ ->
                false

    /// A directory the corpus's fixtures live under, given either the
    /// fixture directory itself or the repository containing it.
    let private asFixtureDir (dir: string) =
        if isCorpusDir dir then
            Some dir
        else
            let nested = Path.Combine(dir, "wire-fixtures")
            if isCorpusDir nested then Some nested else None

    /// Where the fallback search is anchored, and which working trees
    /// it must refuse to read — see the file header's corpus-resolution
    /// section. Resolved once: the anchoring shells git, and resolving
    /// it per probe would turn one search into many.
    let private anchoring = lazy (CorpusAnchor.resolve (repoRoot ()))

    let private searchRoots () =
        let anchor = anchoring.Value.Anchor

        [
            repoRoot ()
            anchor
            Path.GetFullPath(Path.Combine(anchor, ".."))
            Path.GetFullPath(Path.Combine(anchor, "..", ".."))
            Path.GetFullPath(Path.Combine(anchor, "..", "..", ".."))
        ]
        |> List.distinct

    /// Bounded breadth-first walk: a corpus checked out anywhere within
    /// three levels of an enclosing directory is found, and the walk
    /// never descends into build output — nor into a different working
    /// tree of this repository, whose contents are transient sibling
    /// state and would make resolution non-deterministic between runs.
    let private search (root: string) (maxDepth: int) =
        let rec go (dir: string) (depth: int) =
            if CorpusAnchor.excluded anchoring.Value dir then
                None
            else
                match asFixtureDir dir with
                | Some found -> Some found
                | None when depth >= maxDepth -> None
                | None ->
                    let children =
                        try
                            Directory.EnumerateDirectories dir
                            |> Seq.filter (fun d -> not (pruned.Contains(Path.GetFileName d)))
                            |> Seq.toList
                        with _ -> []

                    children |> List.tryPick (fun child -> go child (depth + 1))

        if Directory.Exists root then go root 0 else None

    /// `git <arguments>` in `workingDir`, its standard output exactly as
    /// written. Byte-exact because the archive read below is binary,
    /// which is why this is not `CorpusAnchor`'s helper (that one trims
    /// text). A non-zero exit is an `Error` carrying git's own account.
    let git (workingDir: string) (arguments: string list) : Result<byte[], string> =
        let shown = String.concat " " arguments

        try
            let psi = Diagnostics.ProcessStartInfo "git"

            for argument in arguments do
                psi.ArgumentList.Add argument

            psi.WorkingDirectory <- workingDir
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false
            psi.CreateNoWindow <- true

            use proc = Diagnostics.Process.Start psi
            let stderr = proc.StandardError.ReadToEndAsync()
            use buffer = new MemoryStream()
            proc.StandardOutput.BaseStream.CopyTo buffer

            if not (proc.WaitForExit 60000) then
                proc.Kill true
                Error $"git {shown} did not finish within a minute"
            elif proc.ExitCode <> 0 then
                Error $"git {shown} exited {proc.ExitCode}: {stderr.Result.Trim()}"
            else
                Ok(buffer.ToArray())
        with ex ->
            Error $"git {shown} could not be run: {ex.Message}"

    /// The corpus at `commit`, read out of the history of the git clone
    /// `fixtureDir` sits in, into a scratch directory that is removed
    /// when the process exits. Refused when the clone does not contain
    /// `commit`, or when the manifest read there does not hash to
    /// `manifestDigest` — the two pins name one revision, so a mismatch
    /// is a defect in the pins, never a corpus to certify against.
    let readAt (fixtureDir: string) (commit: string) (manifestDigest: string) : Result<string, string> =
        match git fixtureDir [ "merge-base"; "--is-ancestor"; commit; "HEAD" ] with
        | Error _ -> Error $"the git clone holding '{fixtureDir}' does not contain revision {commit}"
        | Ok _ ->
            // Run from the fixture directory, `git archive` writes that
            // directory's tree at the revision, entries relative to it.
            match git fixtureDir [ "archive"; "--format=zip"; commit ] with
            | Error why -> Error $"revision {commit} could not be read from the clone's history: {why}"
            | Ok zip ->
                // Owned by the run: the corpus is read for as long as the
                // test process lives, and deleted when it exits.
                let scratch = TempDir.forRun "model-execution-corpus"
                let remove () = (scratch :> IDisposable).Dispose()

                try
                    use archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read)

                    archive.ExtractToDirectory scratch.Path
                    let digest = Digest.hex (File.ReadAllBytes(scratch.File "manifest.json"))

                    if digest = manifestDigest then
                        Ok scratch.Path
                    else
                        remove ()

                        Error
                            $"the corpus manifest at revision {commit} hashes to {digest}, not to the pinned {manifestDigest}: the two pins disagree, and they move together"
                with ex ->
                    remove ()
                    Error $"the corpus at revision {commit} could not be unpacked: {ex.Message}"

    /// The resolved fixture directory and one sentence saying how it was
    /// reached, or a failure naming what was tried. Never returns
    /// "absent" as a success.
    let locate () : string * string =
        let fromEnv =
            match Environment.GetEnvironmentVariable envVar with
            | null
            | "" -> None
            | raw ->
                let trimmed = raw.Trim()

                match asFixtureDir trimmed with
                | Some found -> Some found
                | None ->
                    failwithf
                        "%s is set to '%s', which is not a model-execution conformance corpus (no manifest.json declaring specification '%s' there or under wire-fixtures/). Point it at the corpus checkout."
                        envVar
                        trimmed
                        Pin.specification

        match fromEnv with
        | Some found -> found, $"{envVar} names '{found}'"
        | None ->
            match searchRoots () |> List.tryPick (fun root -> search root 3) with
            | Some found when Digest.hex (File.ReadAllBytes(Path.Combine(found, "manifest.json"))) = Pin.manifestDigest ->
                found, $"the corpus found at '{found}' is at the pinned revision"
            | Some found ->
                match readAt found Pin.commit Pin.manifestDigest with
                | Ok scratch ->
                    let note =
                        $"the corpus found at '{found}' is not at the pinned revision, so this run certifies against revision {Pin.commit} read from that clone's own history (into '{scratch}', removed when the run exits)"

                    eprintfn "model-execution conformance: %s." note
                    scratch, note
                | Error why ->
                    found,
                    $"the corpus found at '{found}' is not at the pinned revision, and the pinned revision could not be read from its history: {why}"
            | None ->
                let worktreeNote =
                    match CorpusAnchor.mainWorkingTree (repoRoot ()) with
                    | Some main ->
                        $" This checkout is a linked git worktree; the search already ran from its main working tree ('{main}'), so a corpus resolvable from the main checkout needs no env var here — this one is absent from both."
                    | None -> ""

                failwithf
                    "ENVIRONMENTAL FAILURE — the model-execution conformance corpus is absent; this is not a defect in the code under test. Set %s to a corpus checkout: a directory whose manifest.json declares specification '%s', or the directory holding that under wire-fixtures/. With the env var unset, the corpus is searched for within three directory levels of each of: %s.%s A corpus under a different git worktree of this repository is never accepted. The hard failure is by design — a conformance run without its corpus certifies nothing, so it must not be mistaken for a pass. The corpus revision this build is pinned to is %s; `git -C <clone> worktree add <path> <that revision>` makes a checkout of it."
                    envVar
                    Pin.specification
                    (searchRoots () |> String.concat "; ")
                    worktreeNote
                    Pin.commit

    let private resolved = lazy (locate ())

    let dir = lazy (fst resolved.Value)

    /// How this run reached its corpus, in one sentence.
    let provenance () = snd resolved.Value

    /// What a machine whose corpus is not at the pin does about it. The
    /// same remedy the testing conventions give.
    let remedy =
        $"Set {envVar} to a checkout of the specification at revision {Pin.commit} (a worktree beside the clone does it: `git -C <clone> worktree add ../fuaran-model-execution-spec-pin {Pin.commit}`, then point {envVar} at its wire-fixtures directory), or pull the clone so that it contains {Pin.commit} and leave {envVar} unset: the harness then reads that revision from the clone's own history."

    let path (relative: string) =
        Path.Combine(dir.Value, relative.Replace('/', Path.DirectorySeparatorChar))

    let bytes (relative: string) = File.ReadAllBytes(path relative)

// ─── Canonical JSON (§3) ─────────────────────────────────────────────

/// A canonical-JSON value. `JRec` preserves declaration order (§3.1
/// rule 3); `JMap` sorts ordinally by key (rule 4). They are separate
/// cases because that difference is the divergence from JCS most likely
/// to bite, and a single "object" case would erase it.
type J =
    | JStr of string
    /// A numeric literal already rendered by the rules of §3.1.
    | JNum of string
    | JBool of bool
    | JNull
    | JRec of (string * J) list
    | JMap of (string * J) list
    | JArr of J list

[<RequireQualifiedAccess>]
module Canonical =

    let ordinal (a: string) (b: string) = String.CompareOrdinal(a, b)

    /// §3.1 rule 6 — escape the quote, the backslash and everything
    /// below U+0020, using a short escape where one exists. Everything
    /// at or above U+0020, non-ASCII included, is emitted literally.
    let escape (s: string) =
        let sb = StringBuilder(s.Length + 8)

        for ch in s do
            match ch with
            | '"' -> sb.Append "\\\"" |> ignore
            | '\\' -> sb.Append "\\\\" |> ignore
            | '\b' -> sb.Append "\\b" |> ignore
            | '\f' -> sb.Append "\\f" |> ignore
            | '\n' -> sb.Append "\\n" |> ignore
            | '\r' -> sb.Append "\\r" |> ignore
            | '\t' -> sb.Append "\\t" |> ignore
            | c when c < ' ' -> sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", int c) |> ignore
            | c -> sb.Append c |> ignore

        sb.ToString()

    /// §3.1 rule 9 — the ECMAScript `Number::toString` algorithm: the
    /// shortest decimal that round-trips to the same IEEE-754 double,
    /// rendered with ECMAScript's exponent thresholds rather than
    /// .NET's. Implemented rather than delegated because .NET renders
    /// `1e-7` as `1E-07`, which is a different document.
    let real (x: float) =
        if Double.IsNaN x || Double.IsInfinity x then
            failwithf "a non-finite value must never reach the wire (§3.1 rule 9): %f" x
        elif x = 0.0 then
            // Covers negative zero, which serialises as `0`.
            "0"
        else
            let negative = x < 0.0
            let magnitude = abs x
            let shortest = magnitude.ToString("R", CultureInfo.InvariantCulture)

            let mantissa, exponent =
                match shortest.IndexOfAny [| 'E'; 'e' |] with
                | -1 -> shortest, 0
                | i -> shortest.Substring(0, i), Int32.Parse(shortest.Substring(i + 1), CultureInfo.InvariantCulture)

            let integral, fractional =
                match mantissa.IndexOf '.' with
                | -1 -> mantissa, ""
                | i -> mantissa.Substring(0, i), mantissa.Substring(i + 1)

            // Reduce to `0.<digits> × 10^n`, the form the ECMAScript
            // rule is stated over.
            let raw = integral + fractional
            let stripped = raw.TrimStart '0'
            let n = integral.Length + exponent - (raw.Length - stripped.Length)
            let digits = stripped.TrimEnd '0'
            let k = digits.Length

            let core =
                if k <= n && n <= 21 then
                    digits + String('0', n - k)
                elif 0 < n && n <= 21 then
                    digits.Substring(0, n) + "." + digits.Substring n
                elif -6 < n && n <= 0 then
                    "0." + String('0', -n) + digits
                else
                    let e = n - 1
                    let sign = if e >= 0 then "+" else "-"

                    let head =
                        if k = 1 then
                            digits
                        else
                            digits.Substring(0, 1) + "." + digits.Substring 1

                    head + "e" + sign + string (abs e)

            if negative then "-" + core else core

    /// §3.1 rule 8 — 64-bit integers are decimal strings with an
    /// explicit sign, zero included.
    let int64Literal (v: int64) =
        if v >= 0L then "+" + string v else string v

    let rec internal write (sb: StringBuilder) (value: J) =
        match value with
        | JStr s -> sb.Append('"').Append(escape s).Append('"') |> ignore
        | JNum n -> sb.Append n |> ignore
        | JBool b -> sb.Append(if b then "true" else "false") |> ignore
        | JNull -> sb.Append "null" |> ignore
        | JRec fields -> writeObject sb fields
        | JMap entries -> writeObject sb (entries |> List.sortWith (fun (a, _) (b, _) -> ordinal a b))
        | JArr items ->
            sb.Append '[' |> ignore

            items
            |> List.iteri (fun i item ->
                if i > 0 then
                    sb.Append ',' |> ignore

                write sb item)

            sb.Append ']' |> ignore

    and internal writeObject (sb: StringBuilder) (members: (string * J) list) =
        sb.Append '{' |> ignore

        members
        |> List.iteri (fun i (name, value) ->
            if i > 0 then
                sb.Append ',' |> ignore

            sb.Append('"').Append(escape name).Append("\":") |> ignore
            write sb value)

        sb.Append '}' |> ignore

    /// The canonical bytes of a value: UTF-8, no byte-order mark, no
    /// insignificant whitespace anywhere.
    let toBytes (value: J) =
        let sb = StringBuilder()
        write sb value
        UTF8Encoding(false).GetBytes(sb.ToString())

    let toText (value: J) = Encoding.UTF8.GetString(toBytes value)

// ─── Minting canonicalisation (§4.5, `canonical-json-sha256-v1`) ──────

[<RequireQualifiedAccess>]
module Minting =

    /// The registered identifier of the minting rule implemented here.
    let algorithm = "canonical-json-sha256-v1"

    /// §4.5 step 2 — the same encoding as §3, with two differences that
    /// exist because a specification's interior is not a versioned
    /// record: **every** object's members sort (not only a map's), and
    /// there is no 64-bit-integer string form inside a payload.
    let rec private ofElement (e: JsonElement) : J =
        match e.ValueKind with
        | JsonValueKind.Object ->
            e.EnumerateObject()
            |> Seq.map (fun p -> p.Name, ofElement p.Value)
            |> List.ofSeq
            |> JMap
        | JsonValueKind.Array -> e.EnumerateArray() |> Seq.map ofElement |> List.ofSeq |> JArr
        | JsonValueKind.String -> JStr(e.GetString())
        | JsonValueKind.Number -> JNum(Canonical.real (e.GetDouble()))
        | JsonValueKind.True -> JBool true
        | JsonValueKind.False -> JBool false
        | JsonValueKind.Null -> JNull
        | other -> failwithf "a rendering carried an unexpected JSON value kind: %A" other

    /// The intermediate bytes of §4.5 step 2. Derived, never
    /// authoritative — the rule is. Written out so an implementation
    /// that mints the wrong digest can see *where* it diverged.
    let canonicalBytes (rendering: string) : byte[] =
        use doc = JsonDocument.Parse rendering
        Canonical.toBytes (ofElement doc.RootElement)

    /// §4.5 step 3 — the content address that is `specHash`.
    let mint (rendering: string) : string =
        Digest.contentAddress (canonicalBytes rendering)

// ─── The specification's shapes (§5) ─────────────────────────────────

type SpecContentRef = {
    Format: string
    Hash: string
    RowCount: int64 option
}

type SpecVintageRef = {
    DatasetId: string
    Version: int
    ContentRef: SpecContentRef option
}

type SpecResolvedVintage = {
    Ref: SpecVintageRef
    CreatedAt: DateTimeOffset
    IsLatest: bool
}

/// `Unit` is a late member (§3.1 rule 5): `None` is encoded by omission,
/// never as `null`.
/// §5.8 — what a model says, as a value read off a fitted artifact.
/// The kinds are closed (§7.10).
[<RequireQualifiedAccess>]
type SpecQuantityValue =
    | Scalar of value: float
    | Interval of low: float * high: float
    /// Ordinal-sorted keys on the wire; carried, never compared.
    | Distribution of buckets: (string * float) list
    | Categorical of label: string

type SpecQuantity = {
    Name: string
    /// Late: omitted for the whole model.
    Scope: string option
    /// Late: omitted where the quantity states no unit.
    Unit: string option
    Value: SpecQuantityValue
}

/// §5.9 — the quantity a row read: its address in the snapshot and its
/// unit. Its optional members are late from its first day.
type SpecQuantityRef = {
    Name: string
    Scope: string option
    Unit: string option
}

type SpecGate = {
    Name: string
    Threshold: float
    Unit: string option
    Direction: string
}

/// `Unit` is a late member, as on `SpecGate`.
type SpecGateVerdict = {
    Name: string
    Threshold: float
    Unit: string option
    Direction: string
    Observed: float
    Passed: bool
}

/// The closed refusal vocabulary of §5.7.1, plus the case a reader
/// synthesises for a class registered after this version (§5.7.2
/// rule 2) — modelled explicitly so "read it as unspecified" is a value
/// a test can assert rather than a behaviour a reader claims.
type SpecRefusal =
    | EnvelopeVersionMismatch of received: int * accepted: int list
    | UnknownDocumentKind of kind: string * known: string list
    | InvalidSubmission of reason: string
    | InvalidQuery of reason: string
    | UnknownProvider of kind: string * known: string list
    | BudgetDenied of quota: float * spent: float * unit: string
    | GateFailed of verdicts: SpecGateVerdict list
    | PolicyRefused of rule: string
    | ScopeUnavailable
    | Forbidden of reason: string
    | NotFound of what: string * id: string
    | SubstrateUnavailable of surface: string
    | ScoreRefused of reason: string * detail: string
    | StorageFailure of reason: string
    | Unspecified of message: string
    /// Registered after version 1 (§5.7.1), so its members are declared
    /// from its first day: an absent unit is `null`, not omitted.
    | GateUnitMismatch of name: string * unit: string option * reported: string option
    /// The provider declined the work and said why (§5.7.1): an answer,
    /// terminal, distinct from a failure. Registered after version 1, so
    /// its members are declared from its first day.
    | ProviderRefused of reason: string * detail: string
    | UnrecognisedClass of className: string * message: string

type SpecFitSubmission = {
    Vintage: SpecVintageRef
    SpecPayload: string
    SpecHash: string
    SpecHashAlgorithm: string
    ProviderKind: string
    Seed: int64
    Gates: SpecGate list
    SubmitterClass: string
}

type SpecFitSubmissionBatch = {
    BatchId: string
    Submissions: SpecFitSubmission list
}

type SpecAcceptedItem = { Index: int; JobId: string }

type SpecRejectedItem = { Index: int; Reason: SpecRefusal }

type SpecSubmissionReceipt = {
    BatchId: string
    ItemCount: int
    Accepted: SpecAcceptedItem list
    Rejected: SpecRejectedItem list
}

type SpecArtifactRef = {
    ArtifactId: string
    ContentHash: string
    Format: string option
}

type SpecCompositeKey = {
    SpecHash: string
    Vintage: SpecVintageRef
    Seed: int64
    ProviderId: string
    ProviderVersion: string
}

type SpecTiming = {
    SubmittedAt: DateTimeOffset
    StartedAt: DateTimeOffset option
    CompletedAt: DateTimeOffset option
    DurationMs: int64 option
}

type SpecCost = { Unit: string; Amount: float }

type SpecOutputSnapshot = {
    CompositeKeyHash: string
    CompositeKey: SpecCompositeKey
    Quantities: SpecQuantity list
    RecordedAt: DateTimeOffset
}

/// §5.9 — what the judging party does with a verdict. Closed (§7.10).
[<RequireQualifiedAccess>]
type SpecForce =
    | Hard
    | Soft of weight: float
    | Report

/// §5.9 — a verdict as recorded, never recomputed. Closed (§7.10).
[<RequireQualifiedAccess>]
type SpecVerdict =
    | Pass
    | Fail
    | Unevaluated of reason: string

type SpecScoreRow = {
    CriterionId: string
    Force: SpecForce
    /// Opaque: carried, never resolved.
    Source: string
    Strength: string
    Verdict: SpecVerdict
    /// Late.
    Value: SpecQuantityValue option
    /// Late, and always absent on an `unevaluated` row.
    Margin: float option
    /// Late.
    Quantity: SpecQuantityRef option
}

type SpecScorecard = {
    CompositeKeyHash: string
    CompositeKey: SpecCompositeKey
    /// Opaque: the criteria set does not cross, so nothing recomputes it.
    CriteriaHash: string
    Rows: SpecScoreRow list
    RecordedAt: DateTimeOffset
}

type SpecFitOutcome = {
    CompositeKeyHash: string
    CompositeKey: SpecCompositeKey
    ArtifactRef: SpecArtifactRef option
    Diagnostics: (string * float) list
    /// A late member (§3.1 rule 5): an empty list is encoded by omission.
    DiagnosticUnits: (string * string) list
    GateVerdicts: SpecGateVerdict list
    Status: string
    /// A late member (§3.1 rule 5): the provider's refusal, carried when,
    /// and only when, the status is `refused` (§5.4).
    Refusal: SpecRefusal option
    Timing: SpecTiming
    Cost: SpecCost option
    Annotations: (string * string) list
    RegisteredAt: DateTimeOffset
}

type SpecPage = { Cursor: string option; Limit: int }

type SpecRegistryQuery = {
    SpecHashes: string list
    Vintages: SpecVintageRef list
    Statuses: string list
    BatchId: string option
    Page: SpecPage
}

type SpecOutcomePage = {
    Outcomes: SpecFitOutcome list
    NextCursor: string option
}

type SpecScoreRequest = {
    ArtifactKeyHash: string
    Input: SpecVintageRef
    OutputDatasetId: string
}

type SpecBody =
    | BVintageRef of SpecVintageRef
    | BResolvedVintage of SpecResolvedVintage
    | BFitSubmission of SpecFitSubmission
    | BFitSubmissionBatch of SpecFitSubmissionBatch
    | BSubmissionReceipt of SpecSubmissionReceipt
    | BCompositeKey of SpecCompositeKey
    | BFitOutcome of SpecFitOutcome
    | BRegistryQuery of SpecRegistryQuery
    | BOutcomePage of SpecOutcomePage
    | BScoreRequest of SpecScoreRequest
    | BRefusal of SpecRefusal
    | BOutputSnapshot of SpecOutputSnapshot
    | BScorecard of SpecScorecard

type SpecEnvelope = {
    EnvelopeVersion: int
    Kind: string
    Body: SpecBody
}

// ─── Registries (§7) ─────────────────────────────────────────────────

[<RequireQualifiedAccess>]
module Registry =

    /// §7.1 — the values `envelope.kind` may take.
    let kinds = [
        "vintageRef"
        "resolvedVintage"
        "fitSubmission"
        "fitSubmissionBatch"
        "submissionReceipt"
        "compositeKey"
        "fitOutcome"
        "registryQuery"
        "outcomePage"
        "scoreRequest"
        "refusal"
        "outputSnapshot"
        "scorecard"
    ]

    /// §7.5 — closed. An unrecognised direction is refused, never
    /// defaulted: a gate whose direction is guessed is a gate that
    /// silently passes.
    let gateDirections = [ "atLeast"; "atMost" ]

    /// §7.6 — closed at version 1.
    let submitterClasses = [ "human"; "scheduled"; "agent" ]

    /// §7.7 — the registered outcome lifecycle statuses. Open for addition,
    /// so a query naming one outside it is refused (`query-status-unknown`)
    /// while an outcome is read whatever its status.
    let lifecycleStatuses = [ "registered"; "accepted"; "approved"; "retired"; "failed"; "refused" ]

    /// §7.10 — the output vocabularies, each closed at version 1.
    let quantityValueKinds = [ "scalar"; "interval"; "distribution"; "categorical" ]

    let forceKinds = [ "hard"; "soft"; "report" ]

    let strengths = [ "firm"; "typical"; "weak" ]

    let verdictKinds = [ "pass"; "fail"; "unevaluated" ]

    /// §7.2 / §7.3 — the common lexical rule for a registered
    /// identifier: lowercase, digits, interior hyphens.
    let isLexical (s: string) =
        not (String.IsNullOrEmpty s)
        && s
           |> Seq.forall (fun c -> (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-')
        && s[0] <> '-'
        && s[s.Length - 1] <> '-'

    /// §4.1 — `"{algorithm}:{lowercase hex}"`. A bare hex string with no
    /// algorithm prefix is not a content address.
    let isContentAddress (s: string) =
        match s with
        | null
        | "" -> false
        | _ ->
            match s.IndexOf ':' with
            | i when i <= 0 || i = s.Length - 1 -> false
            | i ->
                let algorithm = s.Substring(0, i)
                let hex = s.Substring(i + 1)

                isLexical algorithm
                && hex |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))

// ─── Unit text (§3.5) ────────────────────────────────────────────────

/// §3.5 — is a string the canonical text of an admitted unit? Written
/// from the specification's grammar, vocabulary and canonical-text rules,
/// so the corpus's unit vectors are checked by a reader of this harness's
/// own rather than taken on trust. Units are compared by text and never
/// converted, so nothing here relates one unit to another.
[<RequireQualifiedAccess>]
module UnitText =

    /// Space-separated, as §3.5's vocabulary table writes them.
    let private words (text: string) = text.Split ' ' |> List.ofArray

    /// The admitted atoms, and whether each takes a prefix.
    let private atoms =
        dict [
            for a in words "m g s A K mol cd rad sr Hz N Pa J W C V F Ohm S Wb T H lm lx Bq Gy Sv kat L t bar" ->
                a, true
            for a in words "min h d wk a % [ppm] [ppb] [in_i] [ft_i] [yd_i] [mi_i] [lb_av] [oz_av]" -> a, false
        ]

    /// `da` ahead of `d`, so the longer prefix is tried first.
    let private prefixes = words "da Y Z E P T G M k h d c m u n p f a z y"

    /// UCUM arbitrary units that share a currency's shape and are not
    /// currencies.
    let private notCurrencies =
        set [ "[CFU]"; "[PFU]"; "[FFU]"; "[BAU]"; "[PNU]"; "[FEU]"; "[ELU]" ]

    let private alias (token: string) = if token = "l" then "L" else token

    /// An ISO 4217 alphabetic code in brackets. The shape is checked, not
    /// membership of the current list.
    let private isCurrency (token: string) =
        token.Length = 5
        && token[0] = '['
        && token[4] = ']'
        && token.Substring(1, 3) |> Seq.forall (fun c -> c >= 'A' && c <= 'Z')
        && not (notCurrencies.Contains token)

    /// A token as `(atom, prefix)`: a whole atom first, and prefix and
    /// atom only when it is not one. A prefix on an atom that takes none
    /// is not admitted.
    let private atomOf (token: string) : (string * string) option =
        let whole = alias token

        if atoms.ContainsKey whole || isCurrency token then
            Some(whole, "")
        else
            prefixes
            |> List.filter (fun prefix ->
                token.StartsWith(prefix, StringComparison.Ordinal)
                && token.Length > prefix.Length)
            |> List.tryPick (fun prefix ->
                let rest = alias (token.Substring prefix.Length)

                match atoms.TryGetValue rest with
                | true, takesPrefix -> Some(if takesPrefix then Some(rest, prefix) else None)
                | _ when isCurrency rest -> Some(Some(rest, prefix))
                | _ -> None)
            |> Option.flatten

    exception private NotAUnit of string

    let private fail message = raise (NotAUnit message)

    let private add (acc: Map<string * string, int64>) key e =
        acc |> Map.add key ((acc |> Map.tryFind key |> Option.defaultValue 0L) + e)

    /// The unit's factors, `(atom, prefix) -> exponent`, merged. `.` and
    /// `/` are left-associative with equal precedence, so a sign applies
    /// to the one component that follows it.
    let private parse (text: string) : Map<string * string, int64> =
        let mutable pos = 0

        let at i =
            if i < text.Length then Some text[i] else None

        let rec term (closing: char option) : Map<string * string, int64> =
            let mutable acc = Map.empty
            let mutable sign = 1L

            if at pos = Some '/' then
                sign <- -1L
                pos <- pos + 1

            let mutable fin = false

            while not fin do
                for KeyValue(k, e) in componentAt () do
                    acc <- add acc k (sign * e)

                if pos = text.Length || (closing.IsSome && at pos = closing) then
                    fin <- true
                else
                    match at pos with
                    | Some '.' -> sign <- 1L
                    | Some '/' -> sign <- -1L
                    | Some c -> fail $"unexpected '{c}' at {pos}"
                    | None -> ()

                    pos <- pos + 1

            acc

        and componentAt () : Map<string * string, int64> =
            match at pos with
            | Some '(' ->
                pos <- pos + 1
                let inner = term (Some ')')

                if at pos <> Some ')' then
                    fail $"unclosed '(' at {pos}"

                pos <- pos + 1
                inner
            | Some c when Char.IsAsciiDigit c ->
                // The factor `1` is the only number read; `10*3` and
                // `1000` are consumed whole so they are refused whole.
                let start = pos

                while (match at pos with
                       | Some d -> Char.IsAsciiDigit d || d = '*' || d = '^'
                       | None -> false) do
                    pos <- pos + 1

                if text.Substring(start, pos - start) <> "1" then
                    fail $"a numeric factor at {start}"

                Map.empty
            | _ ->
                let start = pos
                let mutable scanning = true

                while scanning && pos < text.Length do
                    match text[pos] with
                    | '[' ->
                        match text.IndexOf(']', pos) with
                        | -1 -> fail $"unclosed '[' at {pos}"
                        | close -> pos <- close + 1
                    | c when Char.IsAsciiLetter c || c = '%' -> pos <- pos + 1
                    | _ -> scanning <- false

                let token = text.Substring(start, pos - start)

                if token = "" then
                    fail $"expected a unit at {pos}"

                let atom =
                    match atomOf token with
                    | Some a -> a
                    | None -> fail $"'{token}' is not an admitted unit"

                let expStart = pos

                if at pos = Some '+' || at pos = Some '-' then
                    pos <- pos + 1

                let digitsStart = pos

                while (match at pos with
                       | Some d -> Char.IsAsciiDigit d
                       | None -> false) do
                    pos <- pos + 1

                let e =
                    if pos = expStart then
                        1L
                    elif pos = digitsStart then
                        fail $"a sign with no exponent at {expStart}"
                    else
                        match
                            Int64.TryParse(
                                text.Substring(expStart, pos - expStart),
                                NumberStyles.AllowLeadingSign,
                                CultureInfo.InvariantCulture
                            )
                        with
                        | true, v when abs v <= 2147483647L -> v
                        | _ -> fail $"exponent out of range at {expStart}"

                // An exponent of zero removes its atom.
                if e = 0L then Map.empty else Map.ofList [ atom, e ]

        if text.Length = 0 then
            fail "empty"

        let factors = term None

        if pos <> text.Length then
            fail $"unexpected '{text[pos]}' at {pos}"

        factors

    /// The one canonical text of a unit's factors: ordered by atom then
    /// prefix, ordinally; positive exponents first joined by `.`, then
    /// each negative one as `/` and the factor; `1` when there are none.
    let private render (factors: Map<string * string, int64>) =
        let ordered =
            factors
            |> Map.toList
            |> List.filter (fun (_, e) -> e <> 0L)
            |> List.sortWith (fun ((a1, p1), _) ((a2, p2), _) ->
                match Canonical.ordinal a1 a2 with
                | 0 -> Canonical.ordinal p1 p2
                | c -> c)

        let token ((atom, prefix), e: int64) =
            prefix + atom + (if abs e = 1L then "" else string (abs e))

        let up = ordered |> List.filter (fun (_, e) -> e > 0L) |> List.map token
        let down = ordered |> List.filter (fun (_, e) -> e < 0L) |> List.map token

        if List.isEmpty up && List.isEmpty down then
            "1"
        else
            String.Join(".", up) + String.Join("", down |> List.map (fun t -> "/" + t))

    /// Why a text is not canonical unit text, or `None` when it is.
    let violation (text: string) : string option =
        let parsed =
            try
                Ok(parse text)
            with NotAUnit why ->
                Error why

        match parsed with
        | Error why -> Some $"'{text}' is not a unit: {why}"
        | Ok factors ->
            match render factors with
            | canonical when canonical = text -> None
            | canonical -> Some $"'{text}' is not canonical unit text; the unit is written '{canonical}'"

// ─── Encoding back to canonical bytes (§3 + §5 declaration order) ────

[<RequireQualifiedAccess>]
module Encode =

    let private jInt (v: int) = JNum(string v)
    let private jI64 (v: int64) = JStr(Canonical.int64Literal v)
    let private jReal (x: float) = JNum(Canonical.real x)

    let private jOpt (f: 'a -> J) =
        function
        | None -> JNull
        | Some v -> f v

    let private jInstant (v: DateTimeOffset) =
        JStr(v.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))

    /// §3.1 rule 5 — a late member is omitted when it carries nothing,
    /// never encoded as `null` or `{}`.
    let private late (name: string) (value: J option) =
        match value with
        | Some v -> [ name, v ]
        | None -> []

    let contentRef (c: SpecContentRef) =
        JRec [
            "format", JStr c.Format
            "hash", JStr c.Hash
            "rowCount", jOpt jI64 c.RowCount
        ]

    let vintageRef (v: SpecVintageRef) =
        JRec [
            "datasetId", JStr v.DatasetId
            "version", jInt v.Version
            "contentRef", jOpt contentRef v.ContentRef
        ]

    let resolvedVintage (r: SpecResolvedVintage) =
        JRec [
            "ref", vintageRef r.Ref
            "createdAt", jInstant r.CreatedAt
            "isLatest", JBool r.IsLatest
        ]

    let gate (g: SpecGate) =
        JRec [
            "name", JStr g.Name
            "threshold", jReal g.Threshold
            yield! late "unit" (g.Unit |> Option.map JStr)
            "direction", JStr g.Direction
        ]

    let gateVerdict (v: SpecGateVerdict) =
        JRec [
            "name", JStr v.Name
            "threshold", jReal v.Threshold
            yield! late "unit" (v.Unit |> Option.map JStr)
            "direction", JStr v.Direction
            "observed", jReal v.Observed
            "passed", JBool v.Passed
        ]

    /// §3.4 — a tagged shape is an ordinary record whose first member is
    /// the discriminator, followed by that case's declared members in
    /// declaration order. There is no nested single-member-object form.
    let refusal (r: SpecRefusal) =
        let tagged cls members = JRec(("class", JStr cls) :: members)

        match r with
        | EnvelopeVersionMismatch(received, accepted) ->
            tagged "envelopeVersionMismatch" [ "received", jInt received; "accepted", JArr(accepted |> List.map jInt) ]
        | UnknownDocumentKind(kind, known) ->
            tagged "unknownDocumentKind" [ "kind", JStr kind; "known", JArr(known |> List.map JStr) ]
        | InvalidSubmission reason -> tagged "invalidSubmission" [ "reason", JStr reason ]
        | InvalidQuery reason -> tagged "invalidQuery" [ "reason", JStr reason ]
        | UnknownProvider(kind, known) ->
            tagged "unknownProvider" [ "kind", JStr kind; "known", JArr(known |> List.map JStr) ]
        | BudgetDenied(quota, spent, unit) ->
            tagged "budgetDenied" [ "quota", jReal quota; "spent", jReal spent; "unit", JStr unit ]
        | GateFailed verdicts -> tagged "gateFailed" [ "verdicts", JArr(verdicts |> List.map gateVerdict) ]
        | PolicyRefused rule -> tagged "policyRefused" [ "rule", JStr rule ]
        | ScopeUnavailable -> tagged "scopeUnavailable" []
        | Forbidden reason -> tagged "forbidden" [ "reason", JStr reason ]
        | NotFound(what, id) -> tagged "notFound" [ "what", JStr what; "id", JStr id ]
        | SubstrateUnavailable surface -> tagged "substrateUnavailable" [ "surface", JStr surface ]
        | ScoreRefused(reason, detail) -> tagged "scoreRefused" [ "reason", JStr reason; "detail", JStr detail ]
        | StorageFailure reason -> tagged "storageFailure" [ "reason", JStr reason ]
        | Unspecified message -> tagged "unspecified" [ "message", JStr message ]
        | GateUnitMismatch(name, unit, reported) ->
            tagged "gateUnitMismatch" [ "name", JStr name; "unit", jOpt JStr unit; "reported", jOpt JStr reported ]
        | ProviderRefused(reason, detail) -> tagged "providerRefused" [ "reason", JStr reason; "detail", JStr detail ]
        | UnrecognisedClass(cls, message) ->
            // Never emitted by a conformant party — §5.7.2 rule 4. It
            // exists so a decoded unknown class is a value, and encoding
            // it back would be inventing a class in a private namespace.
            failwithf "an unrecognised refusal class must not be re-emitted (§5.7.2 rule 4): '%s' / '%s'" cls message

    let fitSubmission (s: SpecFitSubmission) =
        JRec [
            "vintage", vintageRef s.Vintage
            "specPayload", JStr s.SpecPayload
            "specHash", JStr s.SpecHash
            "specHashAlgorithm", JStr s.SpecHashAlgorithm
            "providerKind", JStr s.ProviderKind
            "seed", jI64 s.Seed
            "gates", JArr(s.Gates |> List.map gate)
            "submitterClass", JStr s.SubmitterClass
        ]

    let compositeKey (k: SpecCompositeKey) =
        JRec [
            "specHash", JStr k.SpecHash
            "vintage", vintageRef k.Vintage
            "seed", jI64 k.Seed
            "providerId", JStr k.ProviderId
            "providerVersion", JStr k.ProviderVersion
        ]

    let artifactRef (a: SpecArtifactRef) =
        JRec [
            "artifactId", JStr a.ArtifactId
            "contentHash", JStr a.ContentHash
            "format", jOpt JStr a.Format
        ]

    let timing (t: SpecTiming) =
        JRec [
            "submittedAt", jInstant t.SubmittedAt
            "startedAt", jOpt jInstant t.StartedAt
            "completedAt", jOpt jInstant t.CompletedAt
            "durationMs", jOpt jI64 t.DurationMs
        ]

    let cost (c: SpecCost) =
        JRec [ "unit", JStr c.Unit; "amount", jReal c.Amount ]

    let fitOutcome (o: SpecFitOutcome) =
        JRec [
            "compositeKeyHash", JStr o.CompositeKeyHash
            "compositeKey", compositeKey o.CompositeKey
            "artifactRef", jOpt artifactRef o.ArtifactRef
            "diagnostics", JMap(o.Diagnostics |> List.map (fun (k, v) -> k, jReal v))
            yield!
                late
                    "diagnosticUnits"
                    (match o.DiagnosticUnits with
                     | [] -> None
                     | units -> Some(JMap(units |> List.map (fun (k, u) -> k, JStr u))))
            "gateVerdicts", JArr(o.GateVerdicts |> List.map gateVerdict)
            "status", JStr o.Status
            yield! late "refusal" (o.Refusal |> Option.map refusal)
            "timing", timing o.Timing
            "cost", jOpt cost o.Cost
            "annotations", JMap(o.Annotations |> List.map (fun (k, v) -> k, JStr v))
            "registeredAt", jInstant o.RegisteredAt
        ]

    /// §3.4 — a tagged shape, `kind` first.
    let quantityValue (v: SpecQuantityValue) =
        let tagged kind members = JRec(("kind", JStr kind) :: members)

        match v with
        | SpecQuantityValue.Scalar value -> tagged "scalar" [ "value", jReal value ]
        | SpecQuantityValue.Interval(low, high) -> tagged "interval" [ "low", jReal low; "high", jReal high ]
        | SpecQuantityValue.Distribution buckets ->
            tagged "distribution" [ "buckets", JMap(buckets |> List.map (fun (k, b) -> k, jReal b)) ]
        | SpecQuantityValue.Categorical label -> tagged "categorical" [ "label", JStr label ]

    let quantity (q: SpecQuantity) =
        JRec [
            "name", JStr q.Name
            yield! late "scope" (q.Scope |> Option.map JStr)
            yield! late "unit" (q.Unit |> Option.map JStr)
            "value", quantityValue q.Value
        ]

    let outputSnapshot (s: SpecOutputSnapshot) =
        JRec [
            "compositeKeyHash", JStr s.CompositeKeyHash
            "compositeKey", compositeKey s.CompositeKey
            "quantities", JArr(s.Quantities |> List.map quantity)
            "recordedAt", jInstant s.RecordedAt
        ]

    let force (f: SpecForce) =
        match f with
        | SpecForce.Hard -> JRec [ "kind", JStr "hard" ]
        | SpecForce.Soft weight -> JRec [ "kind", JStr "soft"; "weight", jReal weight ]
        | SpecForce.Report -> JRec [ "kind", JStr "report" ]

    let verdict (v: SpecVerdict) =
        match v with
        | SpecVerdict.Pass -> JRec [ "kind", JStr "pass" ]
        | SpecVerdict.Fail -> JRec [ "kind", JStr "fail" ]
        | SpecVerdict.Unevaluated reason -> JRec [ "kind", JStr "unevaluated"; "reason", JStr reason ]

    let quantityRef (q: SpecQuantityRef) =
        JRec [
            "name", JStr q.Name
            yield! late "scope" (q.Scope |> Option.map JStr)
            yield! late "unit" (q.Unit |> Option.map JStr)
        ]

    let scoreRow (r: SpecScoreRow) =
        JRec [
            "criterionId", JStr r.CriterionId
            "force", force r.Force
            "source", JStr r.Source
            "strength", JStr r.Strength
            "verdict", verdict r.Verdict
            yield! late "value" (r.Value |> Option.map quantityValue)
            yield! late "margin" (r.Margin |> Option.map jReal)
            yield! late "quantity" (r.Quantity |> Option.map quantityRef)
        ]

    let scorecard (c: SpecScorecard) =
        JRec [
            "compositeKeyHash", JStr c.CompositeKeyHash
            "compositeKey", compositeKey c.CompositeKey
            "criteriaHash", JStr c.CriteriaHash
            "rows", JArr(c.Rows |> List.map scoreRow)
            "recordedAt", jInstant c.RecordedAt
        ]

    let registryQuery (q: SpecRegistryQuery) =
        JRec [
            "specHashes", JArr(q.SpecHashes |> List.map JStr)
            "vintages", JArr(q.Vintages |> List.map vintageRef)
            "statuses", JArr(q.Statuses |> List.map JStr)
            "batchId", jOpt JStr q.BatchId
            "page", JRec [ "cursor", jOpt JStr q.Page.Cursor; "limit", jInt q.Page.Limit ]
        ]

    let scoreRequest (s: SpecScoreRequest) =
        JRec [
            "artifactKeyHash", JStr s.ArtifactKeyHash
            "input", vintageRef s.Input
            "outputDatasetId", JStr s.OutputDatasetId
        ]

    let body (value: SpecBody) =
        match value with
        | BVintageRef v -> vintageRef v
        | BResolvedVintage r -> resolvedVintage r
        | BFitSubmission s -> fitSubmission s
        | BFitSubmissionBatch batch ->
            JRec [
                "batchId", JStr batch.BatchId
                "submissions", JArr(batch.Submissions |> List.map fitSubmission)
            ]
        | BSubmissionReceipt r ->
            JRec [
                "batchId", JStr r.BatchId
                "itemCount", jInt r.ItemCount
                "accepted",
                JArr(
                    r.Accepted
                    |> List.map (fun a -> JRec [ "index", jInt a.Index; "jobId", JStr a.JobId ])
                )
                "rejected",
                JArr(
                    r.Rejected
                    |> List.map (fun a -> JRec [ "index", jInt a.Index; "reason", refusal a.Reason ])
                )
            ]
        | BCompositeKey k -> compositeKey k
        | BFitOutcome o -> fitOutcome o
        | BRegistryQuery q -> registryQuery q
        | BOutcomePage p ->
            JRec [
                "outcomes", JArr(p.Outcomes |> List.map fitOutcome)
                "nextCursor", jOpt JStr p.NextCursor
            ]
        | BScoreRequest s -> scoreRequest s
        | BRefusal r -> refusal r
        | BOutputSnapshot s -> outputSnapshot s
        | BScorecard c -> scorecard c

    let envelope (e: SpecEnvelope) =
        JRec [
            "envelopeVersion", jInt e.EnvelopeVersion
            "kind", JStr e.Kind
            "body", body e.Body
        ]

    let bytes (e: SpecEnvelope) = Canonical.toBytes (envelope e)

// ─── Decoding, with the executor's refusal obligations (§9.1) ────────

/// A refusal raised during decoding, carrying the corpus's stable
/// reject-class identifier alongside the refusal a conformant party
/// emits. The class is normative; the wording never is.
exception Refused of rejectClass: string * refusal: SpecRefusal

[<RequireQualifiedAccess>]
module Decode =

    let private refuse rejectClass refusal = raise (Refused(rejectClass, refusal))

    let private malformed reason =
        refuse "envelope-malformed" (InvalidSubmission reason)

    let private prop (e: JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v -> v
        | _ -> malformed $"member '{name}' is absent"

    let private expect (kind: JsonValueKind) (name: string) (e: JsonElement) =
        if e.ValueKind <> kind then
            malformed $"member '{name}' is a %A{e.ValueKind} where a %A{kind} was declared"

        e

    let private str e name =
        (expect JsonValueKind.String name (prop e name)).GetString()

    let private int32Of e name =
        let v = prop e name

        if v.ValueKind <> JsonValueKind.Number then
            malformed $"member '{name}' is not a number"

        match v.TryGetInt32() with
        | true, i -> i
        | _ -> malformed $"member '{name}' is not a 32-bit integer"

    let private real e name =
        let v = prop e name

        if v.ValueKind <> JsonValueKind.Number then
            malformed $"member '{name}' is not a number"

        v.GetDouble()

    let private boolOf e name =
        let v = prop e name

        match v.ValueKind with
        | JsonValueKind.True -> true
        | JsonValueKind.False -> false
        | _ -> malformed $"member '{name}' is not a boolean"

    /// §3.1 rule 8 — a 64-bit integer is a sign-prefixed decimal string,
    /// and the sign is always present.
    let private int64Of e name =
        let raw = str e name

        if raw.Length < 2 || (raw[0] <> '+' && raw[0] <> '-') then
            malformed $"member '{name}' is a 64-bit integer and must carry an explicit sign (§3.1 rule 8): '{raw}'"

        match Int64.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) with
        | true, v -> v
        | _ -> malformed $"member '{name}' is not a 64-bit integer: '{raw}'"

    let private instant e name =
        let raw = str e name

        match
            DateTimeOffset.TryParseExact(
                raw,
                "yyyy-MM-ddTHH:mm:sszzz",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None
            )
        with
        | true, v -> v
        | _ -> malformed $"member '{name}' is not an ISO-8601 instant with an explicit offset: '{raw}'"

    let private isNull' (e: JsonElement) = e.ValueKind = JsonValueKind.Null

    /// §3.1 rule 5 — an absent optional value is `null`, never omitted,
    /// so an option is read from a member that is always present.
    let private optional (e: JsonElement) (name: string) (read: JsonElement -> 'a) =
        let v = prop e name
        if isNull' v then None else Some(read v)

    /// §3.1 rule 5 — a late member is omitted when it carries nothing,
    /// and a reader treats one that is omitted, or that arrives as `null`,
    /// as carrying nothing.
    let private late (e: JsonElement) (name: string) (read: JsonElement -> 'a) =
        match e.TryGetProperty name with
        | true, v when not (isNull' v) -> Some(read v)
        | _ -> None

    /// A late member's value read as a string, or `malformed`.
    let private lateStr name (v: JsonElement) =
        (expect JsonValueKind.String name v).GetString()

    let private strList e name =
        (expect JsonValueKind.Array name (prop e name)).EnumerateArray()
        |> Seq.map _.GetString()
        |> List.ofSeq

    let private intList e name =
        (expect JsonValueKind.Array name (prop e name)).EnumerateArray()
        |> Seq.map _.GetInt32()
        |> List.ofSeq

    let private contentRef (e: JsonElement) : SpecContentRef =
        let format = str e "format"

        // §7.2 — an unregistered identifier is not an error, but one
        // that violates the lexical rule can never be registered and is
        // therefore always a defect.
        if not (Registry.isLexical format) then
            refuse
                "vintage-format-invalid"
                (InvalidSubmission $"content-ref format '{format}' violates the lexical rule")

        {
            Format = format
            Hash = str e "hash"
            RowCount =
                optional e "rowCount" (fun v ->
                    let raw = v.GetString()

                    if raw.Length < 2 || (raw[0] <> '+' && raw[0] <> '-') then
                        malformed $"rowCount must carry an explicit sign (§3.1 rule 8): '{raw}'"

                    Int64.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture))
        }

    let private vintageRef (e: JsonElement) : SpecVintageRef = {
        DatasetId = str e "datasetId"
        Version = int32Of e "version"
        ContentRef = optional e "contentRef" contentRef
    }

    let private resolvedVintage (e: JsonElement) : SpecResolvedVintage = {
        Ref = vintageRef (expect JsonValueKind.Object "ref" (prop e "ref"))
        CreatedAt = instant e "createdAt"
        IsLatest = boolOf e "isLatest"
    }

    let private gate (e: JsonElement) : SpecGate =
        let direction = str e "direction"

        if not (List.contains direction Registry.gateDirections) then
            refuse
                "submission-gate-direction-unknown"
                (InvalidSubmission $"gate direction '{direction}' is not one of {Registry.gateDirections}")

        let unit = late e "unit" (lateStr "unit")

        // §7.9 `submission-gate-unit-invalid` — a threshold in a unit
        // nobody can read is a threshold nobody can compare against.
        match unit |> Option.bind UnitText.violation with
        | Some why -> refuse "submission-gate-unit-invalid" (InvalidSubmission $"gate unit: {why} (§3.5)")
        | None -> ()

        {
            Name = str e "name"
            Threshold = real e "threshold"
            Unit = unit
            Direction = direction
        }

    let private gateVerdict (e: JsonElement) : SpecGateVerdict = {
        Name = str e "name"
        Threshold = real e "threshold"
        Unit = late e "unit" (lateStr "unit")
        Direction = str e "direction"
        Observed = real e "observed"
        Passed = boolOf e "passed"
    }

    let private array (e: JsonElement) (name: string) (read: JsonElement -> 'a) =
        (expect JsonValueKind.Array name (prop e name)).EnumerateArray()
        |> Seq.map read
        |> List.ofSeq

    /// §3.3 — a map's keys are data. Read in document order; the encoder
    /// sorts.
    let private mapOf (e: JsonElement) (name: string) (read: JsonElement -> 'a) =
        (expect JsonValueKind.Object name (prop e name)).EnumerateObject()
        |> Seq.map (fun p -> p.Name, read p.Value)
        |> List.ofSeq

    let private fitSubmission (e: JsonElement) : SpecFitSubmission =
        let specHash = str e "specHash"

        // §7.9 `submission-spec-hash-absent`. Note what is NOT checked
        // here: whether the hash is the minting of the payload. That is
        // §4.2 rule 2, and it is the whole reason the platform's storage
        // path is safe to key by a value it did not compute.
        if not (Registry.isContentAddress specHash) then
            refuse
                "submission-spec-hash-absent"
                (InvalidSubmission "specHash is empty or is not a content address (§4.1)")

        let submitterClass = str e "submitterClass"

        if not (List.contains submitterClass Registry.submitterClasses) then
            refuse
                "submission-submitter-class-unknown"
                (InvalidSubmission $"submitterClass '{submitterClass}' is not one of {Registry.submitterClasses}")

        let gates = array e "gates" gate

        let duplicates =
            gates
            |> List.countBy _.Name
            |> List.filter (fun (_, n) -> n > 1)
            |> List.map fst

        if not (List.isEmpty duplicates) then
            refuse "submission-gate-duplicate" (InvalidSubmission $"gate declared twice: {duplicates}")

        {
            Vintage = vintageRef (expect JsonValueKind.Object "vintage" (prop e "vintage"))
            SpecPayload = str e "specPayload"
            SpecHash = specHash
            SpecHashAlgorithm = str e "specHashAlgorithm"
            ProviderKind = str e "providerKind"
            Seed = int64Of e "seed"
            Gates = gates
            SubmitterClass = submitterClass
        }

    let private fitSubmissionBatch (e: JsonElement) : SpecFitSubmissionBatch =
        let batchId = str e "batchId"
        let submissions = array e "submissions" fitSubmission

        if String.IsNullOrEmpty batchId || List.isEmpty submissions then
            refuse
                "submission-batch-empty"
                (InvalidSubmission "a batch must carry a batchId and at least one submission")

        {
            BatchId = batchId
            Submissions = submissions
        }

    let private refusal (e: JsonElement) : SpecRefusal =
        match str e "class" with
        | "envelopeVersionMismatch" -> EnvelopeVersionMismatch(int32Of e "received", intList e "accepted")
        | "unknownDocumentKind" -> UnknownDocumentKind(str e "kind", strList e "known")
        | "invalidSubmission" -> InvalidSubmission(str e "reason")
        | "invalidQuery" -> InvalidQuery(str e "reason")
        | "unknownProvider" -> UnknownProvider(str e "kind", strList e "known")
        | "budgetDenied" -> BudgetDenied(real e "quota", real e "spent", str e "unit")
        | "gateFailed" -> GateFailed(array e "verdicts" gateVerdict)
        | "policyRefused" -> PolicyRefused(str e "rule")
        | "scopeUnavailable" -> ScopeUnavailable
        | "forbidden" -> Forbidden(str e "reason")
        | "notFound" -> NotFound(str e "what", str e "id")
        | "substrateUnavailable" -> SubstrateUnavailable(str e "surface")
        | "scoreRefused" -> ScoreRefused(str e "reason", str e "detail")
        | "storageFailure" -> StorageFailure(str e "reason")
        | "unspecified" -> Unspecified(str e "message")
        | "gateUnitMismatch" ->
            GateUnitMismatch(str e "name", optional e "unit" _.GetString(), optional e "reported" _.GetString())
        | "providerRefused" ->
            // §7.9 `refusal-provider-refused-malformed` — a reason a program
            // cannot branch on. A pre-emit obligation (§2): no request path
            // receives a refusal, so the executor that would emit one is
            // the party that must catch it. Checked wherever a refusal
            // rides — on its own, on a receipt, on an outcome — and the
            // platform's own emission is certified by the wire-face arm.
            let stringMember (name: string) =
                match e.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                | _ -> None

            match stringMember "reason", stringMember "detail" with
            | Some reason, Some detail when Registry.isLexical reason -> ProviderRefused(reason, detail)
            | reason, _ ->
                refuse
                    "refusal-provider-refused-malformed"
                    (InvalidSubmission
                        $"a providerRefused states a reason under the lexical rule and a detail (§5.7.1), not reason {reason}")
        | unknown ->
            // §5.7.2 rule 2 — a reader MUST NOT fail on an unrecognised
            // class. It reads it as `unspecified`, keeps whatever
            // human-readable text it can find, and reports the class so
            // an operator can see an upgrade is available.
            let text =
                match e.TryGetProperty "message" with
                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""

            UnrecognisedClass(unknown, text)

    let private artifactRef (e: JsonElement) : SpecArtifactRef = {
        ArtifactId = str e "artifactId"
        ContentHash = str e "contentHash"
        Format = optional e "format" _.GetString()
    }

    let private compositeKey (e: JsonElement) : SpecCompositeKey = {
        SpecHash = str e "specHash"
        Vintage = vintageRef (expect JsonValueKind.Object "vintage" (prop e "vintage"))
        Seed = int64Of e "seed"
        ProviderId = str e "providerId"
        ProviderVersion = str e "providerVersion"
    }

    let private timing (e: JsonElement) : SpecTiming = {
        SubmittedAt = instant e "submittedAt"
        StartedAt = optional e "startedAt" (fun _ -> instant e "startedAt")
        CompletedAt = optional e "completedAt" (fun _ -> instant e "completedAt")
        DurationMs = optional e "durationMs" (fun _ -> int64Of e "durationMs")
    }

    let private cost (e: JsonElement) : SpecCost = {
        Unit = str e "unit"
        Amount = real e "amount"
    }

    /// The composite key a document names its fit by, and the hash it
    /// states for it, refused under `rejectClass` when the two disagree.
    ///
    /// §4.3 consequence 3 — a document whose hash does not equal a
    /// recomputation over its own composite key is CORRUPT and must never
    /// be stored. It is a different condition from an unknown key and is
    /// reported differently: the join that names this fit across two
    /// parties is exactly the value that does not hold. An outcome, a
    /// snapshot (§5.8) and a scorecard (§5.9) name their fit by the same
    /// rule.
    ///
    /// Note this is a rule the receiving party is not merely allowed but
    /// REQUIRED to check, which is the opposite posture from `specHash`
    /// (§4.2 rule 2). The difference is who minted it: a composite-key hash
    /// is computed from members that all cross the wire, so a receiver can
    /// recompute it without interpreting anything it was not given.
    let private keyed (rejectClass: string) (e: JsonElement) =
        let key =
            compositeKey (expect JsonValueKind.Object "compositeKey" (prop e "compositeKey"))

        let declared = str e "compositeKeyHash"
        let recomputed = Digest.contentAddress (Canonical.toBytes (Encode.compositeKey key))

        if declared <> recomputed then
            refuse
                rejectClass
                (InvalidSubmission
                    $"compositeKeyHash '{declared}' is not a recomputation over the document's own compositeKey (which addresses '{recomputed}')")

        declared, key

    let private fitOutcome (e: JsonElement) : SpecFitOutcome =
        let declared, key = keyed "outcome-composite-key-mismatch" e
        let diagnostics = mapOf e "diagnostics" _.GetDouble()

        let diagnosticUnits =
            late e "diagnosticUnits" (fun v ->
                (expect JsonValueKind.Object "diagnosticUnits" v).EnumerateObject()
                |> Seq.map (fun p -> p.Name, lateStr $"diagnosticUnits.{p.Name}" p.Value)
                |> List.ofSeq)
            |> Option.defaultValue []

        let gateVerdicts = array e "gateVerdicts" gateVerdict

        // §7.9 `outcome-diagnostic-unit-invalid` — every unit the outcome
        // states, on a diagnostic or on a verdict, is canonical unit text.
        // Refused rather than normalised: two texts for one unit would give
        // one outcome two encodings.
        let stated =
            (diagnosticUnits |> List.map snd)
            @ (gateVerdicts |> List.choose (fun (v: SpecGateVerdict) -> v.Unit))

        match stated |> List.tryPick UnitText.violation with
        | Some why -> refuse "outcome-diagnostic-unit-invalid" (InvalidSubmission $"{why} (§3.5)")
        | None -> ()

        // §7.9 `outcome-diagnostic-unit-orphan` — a unit for a diagnostic
        // the outcome does not carry is a statement about nothing.
        let names = diagnostics |> List.map fst |> set

        match diagnosticUnits |> List.tryFind (fun (name, _) -> not (names.Contains name)) with
        | Some(name, _) ->
            refuse
                "outcome-diagnostic-unit-orphan"
                (InvalidSubmission $"diagnosticUnits names '{name}', which is not a member of diagnostics (§5.4)")
        | None -> ()

        // §7.9 `outcome-gate-unit-mismatch` — §5.3's gate rule: a verdict
        // is stated in its diagnostic's unit, absent counting as a value.
        // The comparison a mismatched verdict records is one no executor
        // may make, so an outcome carrying it is never stored.
        let units = dict diagnosticUnits

        let reportedFor name =
            match units.TryGetValue name with
            | true, u -> Some u
            | _ -> None

        match gateVerdicts |> List.tryFind (fun v -> v.Unit <> reportedFor v.Name) with
        | Some v ->
            refuse
                "outcome-gate-unit-mismatch"
                (InvalidSubmission
                    $"the verdict on '{v.Name}' is stated in {v.Unit} where its diagnostic is in {reportedFor v.Name} (§5.3)")
        | None -> ()

        let status = str e "status"
        let refusal' = late e "refusal" refusal

        // §7.9 `outcome-refusal-mismatch` — a refused outcome says why, and
        // only a refused outcome carries a refusal: a provider's answer
        // recorded as a fault would be retried, and a fault recorded as an
        // answer would strand work that would succeed on a second attempt.
        if (status = "refused") <> Option.isSome refusal' then
            let carried = if Option.isSome refusal' then "carries" else "carries no"

            refuse
                "outcome-refusal-mismatch"
                (InvalidSubmission
                    $"a '{status}' outcome {carried} refusal: one is carried when, and only when, the status is 'refused' (§5.4)")

        {
            CompositeKeyHash = declared
            CompositeKey = key
            ArtifactRef = optional e "artifactRef" artifactRef
            Diagnostics = diagnostics
            DiagnosticUnits = diagnosticUnits
            GateVerdicts = gateVerdicts
            Status = status
            Refusal = refusal'
            Timing = timing (expect JsonValueKind.Object "timing" (prop e "timing"))
            Cost = optional e "cost" cost
            Annotations = mapOf e "annotations" _.GetString()
            RegisteredAt = instant e "registeredAt"
        }

    let private page (e: JsonElement) : SpecPage =
        let limit = int32Of e "limit"

        if limit < 1 || limit > 1000 then
            refuse "query-limit-out-of-range" (InvalidQuery $"page.limit must be between 1 and 1000, not {limit}")

        {
            Cursor = optional e "cursor" _.GetString()
            Limit = limit
        }

    let private registryQuery (e: JsonElement) : SpecRegistryQuery =
        let statuses = strList e "statuses"

        // §7.9 `query-status-unknown` — a filter on a status nothing can
        // have matches nothing, which reads exactly like an empty result.
        match
            statuses
            |> List.tryFind (fun s -> not (List.contains s Registry.lifecycleStatuses))
        with
        | Some unknown ->
            refuse
                "query-status-unknown"
                (InvalidQuery $"status '{unknown}' is not one of {Registry.lifecycleStatuses} (§7.7)")
        | None -> ()

        {
            SpecHashes = strList e "specHashes"
            Vintages = array e "vintages" vintageRef
            Statuses = statuses
            BatchId = optional e "batchId" _.GetString()
            Page = page (expect JsonValueKind.Object "page" (prop e "page"))
        }

    let private outcomePage (e: JsonElement) : SpecOutcomePage = {
        Outcomes = array e "outcomes" fitOutcome
        NextCursor = optional e "nextCursor" _.GetString()
    }

    let private scoreRequest (e: JsonElement) : SpecScoreRequest =
        let input = vintageRef (expect JsonValueKind.Object "input" (prop e "input"))
        let output = str e "outputDatasetId"

        // §5.6 — writing predictions as a new version of the very
        // dataset they came from makes the input irreproducible.
        if output = input.DatasetId then
            refuse
                "score-output-collides-with-input"
                (InvalidSubmission "outputDatasetId must not equal input.datasetId")

        {
            ArtifactKeyHash = str e "artifactKeyHash"
            Input = input
            OutputDatasetId = output
        }

    /// §5.8 — a tagged shape whose kinds are closed (§7.10).
    let private quantityValue (e: JsonElement) : SpecQuantityValue =
        match str e "kind" with
        | "scalar" -> SpecQuantityValue.Scalar(real e "value")
        | "interval" ->
            let low = real e "low"
            let high = real e "high"

            if low > high then
                refuse
                    "snapshot-interval-inverted"
                    (InvalidSubmission $"an interval's low {low} is above its high {high} (§5.8)")

            SpecQuantityValue.Interval(low, high)
        | "distribution" ->
            let buckets = mapOf e "buckets" _.GetDouble()

            if List.isEmpty buckets then
                refuse
                    "snapshot-distribution-empty"
                    (InvalidSubmission "a distribution states at least one bucket (§5.8)")

            SpecQuantityValue.Distribution buckets
        | "categorical" -> SpecQuantityValue.Categorical(str e "label")
        | kind ->
            refuse
                "snapshot-value-kind-unknown"
                (InvalidSubmission $"quantity value kind '{kind}' is not one of {Registry.quantityValueKinds} (§7.10)")

    let private quantity (e: JsonElement) : SpecQuantity =
        let unit = late e "unit" (lateStr "unit")

        // §7.9 `snapshot-unit-invalid` — refused rather than normalised:
        // two texts for one unit would give one quantity two encodings.
        match unit |> Option.bind UnitText.violation with
        | Some why -> refuse "snapshot-unit-invalid" (InvalidSubmission $"quantity unit: {why} (§3.5)")
        | None -> ()

        {
            Name = str e "name"
            Scope = late e "scope" (lateStr "scope")
            Unit = unit
            Value = quantityValue (expect JsonValueKind.Object "value" (prop e "value"))
        }

    let private outputSnapshot (e: JsonElement) : SpecOutputSnapshot =
        let declared, key = keyed "snapshot-composite-key-mismatch" e
        let quantities = array e "quantities" quantity

        // §5.8 — a quantity is addressed by its fit, its name and its
        // scope, so a snapshot that answers twice answers nothing.
        match
            quantities
            |> List.countBy (fun q -> q.Name, q.Scope)
            |> List.tryFind (fun (_, n) -> n > 1)
        with
        | Some((name, scope), _) ->
            refuse
                "snapshot-quantity-duplicate"
                (InvalidSubmission $"quantity '{name}' is reported twice in scope {scope} (§5.8)")
        | None -> ()

        {
            CompositeKeyHash = declared
            CompositeKey = key
            Quantities = quantities
            RecordedAt = instant e "recordedAt"
        }

    let private unknownVocabulary (what: string) (value: string) (known: string list) =
        refuse "scorecard-vocabulary-unknown" (InvalidSubmission $"{what} '{value}' is not one of {known} (§7.10)")

    let private force (e: JsonElement) : SpecForce =
        match str e "kind" with
        | "hard" -> SpecForce.Hard
        | "soft" -> SpecForce.Soft(real e "weight")
        | "report" -> SpecForce.Report
        | kind -> unknownVocabulary "force" kind Registry.forceKinds

    let private verdict (e: JsonElement) : SpecVerdict =
        match str e "kind" with
        | "pass" -> SpecVerdict.Pass
        | "fail" -> SpecVerdict.Fail
        | "unevaluated" -> SpecVerdict.Unevaluated(str e "reason")
        | kind -> unknownVocabulary "verdict" kind Registry.verdictKinds

    let private quantityRef (e: JsonElement) : SpecQuantityRef =
        let unit = late e "unit" (lateStr "unit")

        // §7.9 `scorecard-unit-invalid` — a row's unit is compared as text
        // with the snapshot's, so it is canonical text or nothing.
        match unit |> Option.bind UnitText.violation with
        | Some why -> refuse "scorecard-unit-invalid" (InvalidSubmission $"row quantity unit: {why} (§3.5)")
        | None -> ()

        {
            Name = str e "name"
            Scope = late e "scope" (lateStr "scope")
            Unit = unit
        }

    let private scoreRow (e: JsonElement) : SpecScoreRow =
        let strength = str e "strength"

        if not (List.contains strength Registry.strengths) then
            unknownVocabulary "strength" strength Registry.strengths

        let verdict' = verdict (expect JsonValueKind.Object "verdict" (prop e "verdict"))

        let margin =
            late e "margin" (fun v -> (expect JsonValueKind.Number "margin" v).GetDouble())

        // §7.9 `scorecard-unevaluated-margin` — a margin is the distance a
        // comparison measured, and an unevaluated row made none.
        match verdict', margin with
        | SpecVerdict.Unevaluated _, Some m ->
            refuse
                "scorecard-unevaluated-margin"
                (InvalidSubmission $"an unevaluated row carries a margin of {m} (§5.9)")
        | _ -> ()

        {
            CriterionId = str e "criterionId"
            Force = force (expect JsonValueKind.Object "force" (prop e "force"))
            Source = str e "source"
            Strength = strength
            Verdict = verdict'
            Value = late e "value" quantityValue
            Margin = margin
            Quantity = late e "quantity" quantityRef
        }

    let private scorecard (e: JsonElement) : SpecScorecard =
        let declared, key = keyed "scorecard-composite-key-mismatch" e
        let rows = array e "rows" scoreRow

        // §5.9 — one criterion has one verdict on one snapshot.
        match rows |> List.countBy _.CriterionId |> List.tryFind (fun (_, n) -> n > 1) with
        | Some(criterion, _) ->
            refuse
                "scorecard-criterion-duplicate"
                (InvalidSubmission $"criterion '{criterion}' has more than one row (§5.9)")
        | None -> ()

        {
            CompositeKeyHash = declared
            CompositeKey = key
            CriteriaHash = str e "criteriaHash"
            Rows = rows
            RecordedAt = instant e "recordedAt"
        }

    /// The receiving path. Everything an executor is obliged to refuse
    /// is refused here; nothing an executor is forbidden to check is
    /// checked here.
    let private envelopeOf (root: JsonElement) : SpecEnvelope =
        if root.ValueKind <> JsonValueKind.Object then
            malformed "an envelope must be an object"

        let version = int32Of root "envelopeVersion"

        // §5.1 — refused whole, never read partially: a member a reader
        // has no field for would otherwise satisfy a requirement by
        // omission.
        if version <> Pin.envelopeVersion then
            refuse "envelope-version-unsupported" (EnvelopeVersionMismatch(version, [ Pin.envelopeVersion ]))

        let kind = str root "kind"

        if not (List.contains kind Registry.kinds) then
            refuse "envelope-kind-unknown" (UnknownDocumentKind(kind, Registry.kinds))

        let body = expect JsonValueKind.Object "body" (prop root "body")

        let decoded =
            match kind with
            | "vintageRef" -> BVintageRef(vintageRef body)
            | "resolvedVintage" -> BResolvedVintage(resolvedVintage body)
            | "fitSubmission" -> BFitSubmission(fitSubmission body)
            | "fitSubmissionBatch" -> BFitSubmissionBatch(fitSubmissionBatch body)
            | "submissionReceipt" ->
                BSubmissionReceipt {
                    BatchId = str body "batchId"
                    ItemCount = int32Of body "itemCount"
                    Accepted =
                        array body "accepted" (fun item -> {
                            Index = int32Of item "index"
                            JobId = str item "jobId"
                        })
                    Rejected =
                        array body "rejected" (fun item -> {
                            Index = int32Of item "index"
                            Reason = refusal (expect JsonValueKind.Object "reason" (prop item "reason"))
                        })
                }
            | "compositeKey" -> BCompositeKey(compositeKey body)
            | "fitOutcome" -> BFitOutcome(fitOutcome body)
            | "registryQuery" -> BRegistryQuery(registryQuery body)
            | "outcomePage" -> BOutcomePage(outcomePage body)
            | "scoreRequest" -> BScoreRequest(scoreRequest body)
            | "refusal" -> BRefusal(refusal body)
            | "outputSnapshot" -> BOutputSnapshot(outputSnapshot body)
            | "scorecard" -> BScorecard(scorecard body)
            | other -> malformed $"unhandled kind '{other}'"

        {
            EnvelopeVersion = version
            Kind = kind
            Body = decoded
        }

    /// `Ok` when the document is accepted; `Error (rejectClass,
    /// refusal)` when a rule of §5 / §7.9 refuses it.
    let envelope (bytes: byte[]) : Result<SpecEnvelope, string * SpecRefusal> =
        try
            use doc = JsonDocument.Parse(ReadOnlyMemory bytes)
            Ok(envelopeOf doc.RootElement)
        with
        | Refused(cls, r) -> Error(cls, r)
        | :? JsonException as ex -> Error("envelope-malformed", InvalidSubmission ex.Message)

// ─── The registered minting rules, partitioned (§7.4, §9.4) ──────────

/// What this harness does with a spec-hash vector, by the minting rule
/// its own submission names. The specification registers two rules and
/// they are not interchangeable over one payload (they write numbers
/// differently), so a vector is recomputed only under the rule it names.
[<RequireQualifiedAccess>]
type MintingSupport =
    /// Minted here: §4.5 canonicalises the payload, then digests it.
    | Minted
    /// Not minted here. The vectors certify carriage (§9.4): each payload
    /// is already the rule's canonical document, so its digest is the
    /// SHA-256 of its bytes and no encoder for the rule is involved.
    | CarriageOnly of why: string

[<RequireQualifiedAccess>]
module MintingRules =

    /// The pipeline hash, registered by citation of the Compute pipeline
    /// wire specification.
    let pipelineHash = "compute-pipeline-sha256-v1"

    /// Every rule the harness recognises. A vector naming any other rule
    /// fails by name, because the harness has no recomputation for it.
    let registered: (string * MintingSupport) list = [
        Minting.algorithm, MintingSupport.Minted
        pipelineHash,
        MintingSupport.CarriageOnly
            "this repository mints no pipeline hash, in shipped code or here; minting one belongs to the Compute package, and docs/platform/testing-conventions.md says where it lands"
    ]

    let tryFind (algorithm: string) =
        registered |> List.tryFind (fst >> (=) algorithm) |> Option.map snd

    /// The bytes a spec-hash vector's digest is computed over, under the
    /// rule its submission names: §4.5's canonical bytes for a rule
    /// minted here, the payload's own bytes for one certified as
    /// carriage.
    let canonicalBytes (submission: SpecFitSubmission) : Result<byte[], string> =
        match tryFind submission.SpecHashAlgorithm with
        | Some MintingSupport.Minted -> Ok(Minting.canonicalBytes submission.SpecPayload)
        | Some(MintingSupport.CarriageOnly _) -> Ok(UTF8Encoding(false).GetBytes submission.SpecPayload)
        | None ->
            let known = registered |> List.map fst |> String.concat ", "

            Error
                $"no recomputation is defined for a spec-hash vector minted under '{submission.SpecHashAlgorithm}'; the rules this harness partitions are {known}. A corpus registering a new rule moves the pin, and the change that moves it decides how the rule is certified."

// ─── The submitter's pre-emit obligation (§4.2 rule 5) ───────────────

[<RequireQualifiedAccess>]
module SubmitterPreEmit =

    /// §4.2 rule 5 — a submitter MUST NOT emit a submission whose
    /// `specHash` is not the minting of its own `specPayload` under the
    /// algorithm it names.
    ///
    /// This is the only check in this file that a receiving party is
    /// **forbidden** to perform (§4.2 rule 2). It lives here, apart from
    /// `Decode`, so that separation is structural rather than a comment:
    /// nothing on the receiving path can reach it.
    ///
    /// A submission naming an unregistered algorithm carries no
    /// obligation this rule can express — that is an ordinary use of an
    /// open registry, not a defect — so it is accepted.
    let check (submission: SpecFitSubmission) : Result<unit, string * SpecRefusal> =
        if submission.SpecHashAlgorithm <> Minting.algorithm then
            Ok()
        else
            let minted = Minting.mint submission.SpecPayload

            if minted = submission.SpecHash then
                Ok()
            else
                Error(
                    "submission-spec-hash-non-canonical",
                    InvalidSubmission
                        $"specHash '{submission.SpecHash}' is not the minting of specPayload under '{Minting.algorithm}' (which mints '{minted}')"
                )

// ─── The manifest (§9) ───────────────────────────────────────────────

type Vector = {
    Id: string
    Family: string
    Profile: string
    Kind: string
    File: string
    Sha256: string
    Reject: string option
    Digest: string option
    CanonicalPayload: string option
    Interpretation: string option
}

type Manifest = {
    Specification: string
    EnvelopeVersion: int
    Families: string list
    Profiles: (string * string list) list
    Vectors: Vector list
    Bytes: byte[]
}

[<RequireQualifiedAccess>]
module Manifest =

    let private optStr (e: JsonElement) (name: string) =
        match e.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None

    let load () : Manifest =
        let raw = Corpus.bytes "manifest.json"
        use doc = JsonDocument.Parse(ReadOnlyMemory raw)
        let root = doc.RootElement

        {
            Specification = root.GetProperty("specification").GetString()
            EnvelopeVersion = root.GetProperty("envelopeVersion").GetInt32()
            Families =
                root.GetProperty("families").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq
            Profiles =
                root.GetProperty("profiles").EnumerateObject()
                |> Seq.map (fun p -> p.Name, (p.Value.EnumerateArray() |> Seq.map _.GetString() |> List.ofSeq))
                |> List.ofSeq
            Vectors =
                root.GetProperty("vectors").EnumerateArray()
                |> Seq.map (fun v -> {
                    Id = v.GetProperty("id").GetString()
                    Family = v.GetProperty("family").GetString()
                    Profile = v.GetProperty("profile").GetString()
                    Kind = v.GetProperty("kind").GetString()
                    File = v.GetProperty("file").GetString()
                    Sha256 = v.GetProperty("sha256").GetString()
                    Reject = optStr v "reject"
                    Digest = optStr v "digest"
                    CanonicalPayload = optStr v "canonicalPayload"
                    Interpretation = optStr v "interpretation"
                })
                |> List.ofSeq
            Bytes = raw
        }

    let instance = lazy (load ())

// ─── The bridge to the platform's wire face, with its carry gaps ─────
//
// Every family round-trips through the real `ModelExecution*` record
// plus a `Residue` naming exactly the members that record does not
// model. Both halves are needed for the round-trip to be byte-exact,
// which is what makes the residue an honest inventory rather than a
// disclaimer: anything omitted from it fails the test.

/// Residue for a refusal: the members the platform's DU case does not
/// carry.
///
/// Declared ahead of the shape residues because the receipt's rejected
/// items carry refusals *as refusals* rather than as flattened class
/// names — so the receipt's residue is expressed in terms of this one.
type RefusalResidue = {
    UnknownProviderKnown: string list
    BudgetUnit: string
    NotFoundId: string
    ScoreReason: string
}

/// Members of a `fitSubmission` the platform's submission record does
/// not carry. The minting rule is not among them: the submission
/// record carries it verbatim, so a rotation is visible on this face,
/// and forge still never re-derives the hash.
type SubmissionResidue = {
    /// A submitter-resolved content ref on the pinned vintage. The
    /// submission record pins by `(datasetId, version)` alone, which
    /// §5.2 declares fully conformant.
    VintageContentRef: SpecContentRef option
}

/// Members of a `submissionReceipt` the platform's receipt record does
/// not carry. The handle is an opaque string on both sides, so nothing
/// is lost inbound, and the receipt carries each typed refusal itself:
/// what remains is only the refusal family's own residue, inventoried
/// once below rather than a second time here.
type ReceiptResidue = {
    /// Per rejected index, the residue of that item's refusal.
    RejectedResidues: (int * RefusalResidue) list
}

/// Members of a `fitOutcome` the platform's outcome record does not
/// carry. The artifact reference with its format, timing, cost, the
/// diagnostics' units and each verdict's unit are not among them: the
/// outcome record carries all of them. What forge's own registry retains
/// for a given outcome is a separate question from what this face can
/// express — the residue is only ever about the latter.
type OutcomeResidue = {
    /// The outcome record keys the vintage as a composed string, which
    /// cannot express a content ref.
    VintageContentRef: SpecContentRef option
}

type QueryResidue = {
    /// The query record carries each vintage as a composed string.
    /// §5.5 requires matching on `(datasetId, version)` only, so nothing
    /// is lost for matching — only for echoing the caller's document
    /// back.
    VintageContentRefs: SpecContentRef option list
}

type ResolvedVintageResidue = {
    /// Advisory at the moment of resolution, and never an identity
    /// input — so its absence from the dataset-version record costs
    /// nothing but is still a difference.
    IsLatest: bool
    /// The dataset-version record's row count is not optional.
    RowCountAbsent: bool
}

[<RequireQualifiedAccess>]
module Bridge =

    // ── Vocabulary mapping ───────────────────────────────────────────
    //
    // The wire vocabulary and the platform's own case-name strings are
    // not the same words. The mapping is here, at the seam, rather than
    // by renaming either side.

    let toWireDirection (d: string) =
        match d with
        | "AtLeast" -> "atLeast"
        | "AtMost" -> "atMost"
        | other -> other

    let ofWireDirection (d: string) =
        match d with
        | "atLeast" -> "AtLeast"
        | "atMost" -> "AtMost"
        | other -> other

    /// The dataset-version key the platform's outcome + query records
    /// use. Composed **without a scope segment**: §6.2 forbids a scope
    /// on the wire, and a receiver resolves its own.
    let datasetKey (v: SpecVintageRef) = $"{v.DatasetId}@v{v.Version}"

    let refusalClassName (r: SpecRefusal) =
        match r with
        | EnvelopeVersionMismatch _ -> "envelopeVersionMismatch"
        | UnknownDocumentKind _ -> "unknownDocumentKind"
        | InvalidSubmission _ -> "invalidSubmission"
        | InvalidQuery _ -> "invalidQuery"
        | UnknownProvider _ -> "unknownProvider"
        | BudgetDenied _ -> "budgetDenied"
        | GateFailed _ -> "gateFailed"
        | PolicyRefused _ -> "policyRefused"
        | ScopeUnavailable -> "scopeUnavailable"
        | Forbidden _ -> "forbidden"
        | NotFound _ -> "notFound"
        | SubstrateUnavailable _ -> "substrateUnavailable"
        | ScoreRefused _ -> "scoreRefused"
        | StorageFailure _ -> "storageFailure"
        | Unspecified _ -> "unspecified"
        | GateUnitMismatch _ -> "gateUnitMismatch"
        | ProviderRefused _ -> "providerRefused"
        | UnrecognisedClass(cls, _) -> cls

    let parseDatasetKey (key: string) =
        match key.LastIndexOf "@v" with
        | -1 -> failwithf "not a dataset-version key: '%s'" key
        | i -> key.Substring(0, i), Int32.Parse(key.Substring(i + 2), CultureInfo.InvariantCulture)

    // ── refusal ──────────────────────────────────────────────────────
    //
    // Kept ahead of the shape families because a receipt's rejected items
    // carry refusals, as refusals.

    /// The refusal classes the platform's closed refusal DU has no case
    /// for. Pinned as a set rather than described in prose: if a case is
    /// added, this pin fails and its author decides deliberately whether
    /// the gap is closed.
    ///
    /// Empty: the DU covers every registered class. It stays a named list
    /// so that the next class registered against the specification lands
    /// here first, as `gateUnitMismatch` (§5.3's gate rule) last did.
    let unmappedRefusalClasses: string list = []

    /// The corpus families no record on the platform's wire face carries.
    /// An output snapshot (§5.8) is emitted by whoever can read a fitted
    /// artifact and a scorecard (§5.9) by whoever judges one; this face is
    /// an executor's and emits neither. Their vectors are certified against
    /// the specification's own model above — every round-trip, hash and
    /// reject class — and the set is pinned, so a family the face starts
    /// carrying, or a new family nothing carries, fails by name.
    let uncarriedFamilies: string list = [ "output-snapshot"; "scorecard" ]

    let emptyRefusalResidue = {
        UnknownProviderKnown = []
        BudgetUnit = ""
        NotFoundId = ""
        ScoreReason = ""
    }

    let toRefusal (r: SpecRefusal) : (ModelExecutionRefusal * RefusalResidue) option =
        match r with
        | InvalidSubmission reason -> Some(ModelExecutionRefusal.InvalidSubmission reason, emptyRefusalResidue)
        | InvalidQuery reason -> Some(ModelExecutionRefusal.InvalidQuery reason, emptyRefusalResidue)
        | UnknownProvider(kind, known) ->
            Some(
                ModelExecutionRefusal.UnknownProvider kind,
                {
                    emptyRefusalResidue with
                        UnknownProviderKnown = known
                }
            )
        | BudgetDenied(quota, spent, unit) ->
            Some(
                ModelExecutionRefusal.BudgetDenied {
                    Domain = ComputeBudget.Domain
                    ScopeId = ""
                    ClassLabel = ""
                    Dimension = ""
                    Quota = decimal quota
                    Spent = decimal spent
                    Requested = 0m
                    PeriodKey = ""
                },
                {
                    emptyRefusalResidue with
                        BudgetUnit = unit
                }
            )
        | ScopeUnavailable -> Some(ModelExecutionRefusal.ScopeUnavailable, emptyRefusalResidue)
        | Forbidden reason -> Some(ModelExecutionRefusal.Forbidden reason, emptyRefusalResidue)
        | NotFound(what, id) ->
            Some(
                ModelExecutionRefusal.NotFound what,
                {
                    emptyRefusalResidue with
                        NotFoundId = id
                }
            )
        | SubstrateUnavailable surface -> Some(ModelExecutionRefusal.SubstrateDisabled surface, emptyRefusalResidue)
        | ScoreRefused(reason, detail) ->
            let scoring =
                match reason with
                | "provider-not-found" -> ModelExecutionScoreRefusal.ProviderNotFound detail
                | "not-approved" -> ModelExecutionScoreRefusal.NotApproved detail
                | "input-schema-mismatch" -> ModelExecutionScoreRefusal.InputSchemaMismatch detail
                | "input-unavailable" -> ModelExecutionScoreRefusal.InputUnavailable detail
                | "provider-failed" -> ModelExecutionScoreRefusal.ProviderFailed("", detail)
                | _ -> ModelExecutionScoreRefusal.StorageFailure detail

            Some(
                ModelExecutionRefusal.ScoreRefused scoring,
                {
                    emptyRefusalResidue with
                        ScoreReason = reason
                }
            )
        | StorageFailure reason -> Some(ModelExecutionRefusal.StorageFailure reason, emptyRefusalResidue)
        | Unspecified message -> Some(ModelExecutionRefusal.Unexpected message, emptyRefusalResidue)
        | EnvelopeVersionMismatch(received, accepted) ->
            Some(ModelExecutionRefusal.EnvelopeVersionMismatch(received, accepted), emptyRefusalResidue)
        | UnknownDocumentKind(kind, known) ->
            Some(ModelExecutionRefusal.UnknownDocumentKind(kind, known), emptyRefusalResidue)
        | GateFailed verdicts ->
            Some(
                ModelExecutionRefusal.GateFailed(
                    verdicts
                    |> List.map (fun v -> {
                        Name = v.Name
                        Threshold = v.Threshold
                        Unit = v.Unit
                        Direction = ofWireDirection v.Direction
                        Observed = v.Observed
                        Passed = v.Passed
                    })
                ),
                emptyRefusalResidue
            )
        | PolicyRefused rule -> Some(ModelExecutionRefusal.PolicyRefused rule, emptyRefusalResidue)
        | GateUnitMismatch(name, unit, reported) ->
            Some(ModelExecutionRefusal.GateUnitMismatch(name, unit, reported), emptyRefusalResidue)
        | ProviderRefused(reason, detail) ->
            Some(
                ModelExecutionRefusal.ProviderRefused(
                    ({ Reason = reason; Detail = detail }: ModelExecutionProviderRefusal)
                ),
                emptyRefusalResidue
            )
        // Unmapped on purpose: §5.7.2 rule 2 says a reader treats an
        // unregistered class AS `unspecified`, so the platform's DU is
        // right not to have a case for it. It is not a carry gap — it is
        // the extension rule working.
        | UnrecognisedClass _ -> None

    let ofRefusal (f: ModelExecutionRefusal) (r: RefusalResidue) : SpecRefusal =
        match f with
        | ModelExecutionRefusal.InvalidSubmission reason -> InvalidSubmission reason
        | ModelExecutionRefusal.InvalidQuery reason -> InvalidQuery reason
        | ModelExecutionRefusal.UnknownProvider kind -> UnknownProvider(kind, r.UnknownProviderKnown)
        | ModelExecutionRefusal.BudgetDenied d -> BudgetDenied(float d.Quota, float d.Spent, r.BudgetUnit)
        | ModelExecutionRefusal.ScopeUnavailable -> ScopeUnavailable
        | ModelExecutionRefusal.Forbidden reason -> Forbidden reason
        | ModelExecutionRefusal.NotFound what -> NotFound(what, r.NotFoundId)
        | ModelExecutionRefusal.SubstrateDisabled surface -> SubstrateUnavailable surface
        | ModelExecutionRefusal.ScoreRefused scoring ->
            let detail =
                match scoring with
                | ModelExecutionScoreRefusal.ProviderNotFound d
                | ModelExecutionScoreRefusal.NotApproved d
                | ModelExecutionScoreRefusal.InputSchemaMismatch d
                | ModelExecutionScoreRefusal.InputUnavailable d
                | ModelExecutionScoreRefusal.StorageFailure d -> d
                | ModelExecutionScoreRefusal.ProviderFailed(_, d) -> d

            ScoreRefused(r.ScoreReason, detail)
        | ModelExecutionRefusal.EnvelopeVersionMismatch(received, accepted) ->
            EnvelopeVersionMismatch(received, accepted)
        | ModelExecutionRefusal.UnknownDocumentKind(kind, known) -> UnknownDocumentKind(kind, known)
        | ModelExecutionRefusal.GateFailed verdicts ->
            GateFailed(
                verdicts
                |> List.map (fun v -> {
                    Name = v.Name
                    Threshold = v.Threshold
                    Unit = v.Unit
                    Direction = toWireDirection v.Direction
                    Observed = v.Observed
                    Passed = v.Passed
                })
            )
        | ModelExecutionRefusal.PolicyRefused rule -> PolicyRefused rule
        | ModelExecutionRefusal.StorageFailure reason -> StorageFailure reason
        | ModelExecutionRefusal.Unexpected message -> Unspecified message
        | ModelExecutionRefusal.GateUnitMismatch(name, unit, reported) -> GateUnitMismatch(name, unit, reported)
        | ModelExecutionRefusal.ProviderRefused refusal -> ProviderRefused(refusal.Reason, refusal.Detail)

    // ── fit submission ───────────────────────────────────────────────

    let toSubmission (s: SpecFitSubmission) : ModelExecutionFitSubmission * SubmissionResidue =
        let forge = {
            DatasetId = s.Vintage.DatasetId
            DatasetVersion = s.Vintage.Version
            SpecPayload = s.SpecPayload
            // Stored exactly as handed. Never re-derived — §4.2 rule 2.
            SpecHash = s.SpecHash
            // Carrying it changes nothing about rule 2: the platform stores the identifier without
            // acting on it, which is what makes a rotation visible without
            // making the hash checkable.
            SpecHashAlgorithm = s.SpecHashAlgorithm
            ProviderKind = s.ProviderKind
            Seed = s.Seed
            Gates =
                s.Gates
                |> List.map (fun g -> {
                    Name = g.Name
                    Threshold = g.Threshold
                    Unit = g.Unit
                    Direction = ofWireDirection g.Direction
                })
            SubmitterClass =
                match SubmitterClass.parse s.SubmitterClass with
                | Some c -> c
                | None -> failwithf "submitter class '%s' is not one the platform models" s.SubmitterClass
        }

        let residue: SubmissionResidue = {
            VintageContentRef = s.Vintage.ContentRef
        }

        forge, residue

    let ofSubmission (f: ModelExecutionFitSubmission) (r: SubmissionResidue) : SpecFitSubmission = {
        Vintage = {
            DatasetId = f.DatasetId
            Version = f.DatasetVersion
            ContentRef = r.VintageContentRef
        }
        SpecPayload = f.SpecPayload
        SpecHash = f.SpecHash
        SpecHashAlgorithm = f.SpecHashAlgorithm
        ProviderKind = f.ProviderKind
        Seed = f.Seed
        Gates =
            f.Gates
            |> List.map (fun g -> {
                Name = g.Name
                Threshold = g.Threshold
                Unit = g.Unit
                Direction = toWireDirection g.Direction
            })
        SubmitterClass = SubmitterClass.label f.SubmitterClass
    }

    // ── batch ────────────────────────────────────────────────────────

    let toBatch (b: SpecFitSubmissionBatch) : ModelExecutionBatchSubmission * SubmissionResidue list =
        let pairs = b.Submissions |> List.map toSubmission

        {
            BatchId = b.BatchId
            Items = pairs |> List.map fst
        },
        pairs |> List.map snd

    let ofBatch (f: ModelExecutionBatchSubmission) (residues: SubmissionResidue list) : SpecFitSubmissionBatch = {
        BatchId = f.BatchId
        Submissions = List.map2 ofSubmission f.Items residues
    }

    // ── receipt ──────────────────────────────────────────────────────

    // The receipt's handle is a string on both sides, so there is nothing
    // to derive and nothing to invert.

    let toReceipt (r: SpecSubmissionReceipt) : ModelExecutionReceipt * ReceiptResidue =
        let rejected =
            r.Rejected
            |> List.map (fun x ->
                match toRefusal x.Reason with
                | Some(forgeRefusal, refusalResidue) -> x.Index, forgeRefusal, refusalResidue
                | None ->
                    // Only `UnrecognisedClass` returns `None`, and a
                    // corpus receipt never carries one — a fixture that
                    // did would be asserting the extension rule, not a
                    // receipt. Loud rather than silently dropped.
                    failwithf "receipt item %d carries a refusal class the platform cannot model" x.Index)

        let forge = {
            BatchId = r.BatchId
            ItemCount = r.ItemCount
            Jobs = r.Accepted |> List.map (fun a -> { Index = a.Index; JobId = a.JobId })
            EnqueueFailures = rejected |> List.map (fun (index, refusal, _) -> index, refusal)
        }

        let residue = {
            RejectedResidues = rejected |> List.map (fun (index, _, res) -> index, res)
        }

        forge, residue

    let ofReceipt (f: ModelExecutionReceipt) (r: ReceiptResidue) : SpecSubmissionReceipt =
        let residues = dict r.RejectedResidues

        {
            BatchId = f.BatchId
            ItemCount = f.ItemCount
            Accepted = f.Jobs |> List.map (fun j -> { Index = j.Index; JobId = j.JobId })
            Rejected =
                f.EnqueueFailures
                |> List.map (fun (index, refusal) -> {
                    Index = index
                    Reason = ofRefusal refusal residues[index]
                })
        }

    // ── outcome ──────────────────────────────────────────────────────

    let toOutcome (o: SpecFitOutcome) : ModelExecutionOutcome * OutcomeResidue =
        let forge = {
            CompositeKeyHash = o.CompositeKeyHash
            SpecHash = o.CompositeKey.SpecHash
            DatasetVersion = datasetKey o.CompositeKey.Vintage
            Seed = o.CompositeKey.Seed
            ProviderId = o.CompositeKey.ProviderId
            ProviderVersion = o.CompositeKey.ProviderVersion
            Artifact =
                o.ArtifactRef
                |> Option.map (fun a -> {
                    ArtifactId = a.ArtifactId
                    ContentHash = a.ContentHash
                    Format = a.Format
                })
            Timing = {
                SubmittedAt = o.Timing.SubmittedAt
                StartedAt = o.Timing.StartedAt
                CompletedAt = o.Timing.CompletedAt
                DurationMs = o.Timing.DurationMs
            }
            Cost = o.Cost |> Option.map (fun c -> { Unit = c.Unit; Amount = c.Amount })
            Diagnostics = Map.ofList o.Diagnostics
            DiagnosticUnits = Map.ofList o.DiagnosticUnits
            GateVerdicts =
                o.GateVerdicts
                |> List.map (fun v -> {
                    Name = v.Name
                    Threshold = v.Threshold
                    Unit = v.Unit
                    Direction = ofWireDirection v.Direction
                    Observed = v.Observed
                    Passed = v.Passed
                })
            Status = o.Status
            Annotations = Map.ofList o.Annotations
            RegisteredAt = o.RegisteredAt
            // §5.4 — the refusal an outcome carries is the provider's.
            Refusal =
                o.Refusal
                |> Option.map (function
                    | ProviderRefused(reason, detail) ->
                        ({ Reason = reason; Detail = detail }: ModelExecutionProviderRefusal)
                    | other -> failwithf "an outcome carries the provider's refusal (§5.4), not %A" other)
        }

        let residue: OutcomeResidue = {
            VintageContentRef = o.CompositeKey.Vintage.ContentRef
        }

        forge, residue

    let ofOutcome (f: ModelExecutionOutcome) (r: OutcomeResidue) : SpecFitOutcome =
        let datasetId, version = parseDatasetKey f.DatasetVersion

        {
            CompositeKeyHash = f.CompositeKeyHash
            CompositeKey = {
                SpecHash = f.SpecHash
                Vintage = {
                    DatasetId = datasetId
                    Version = version
                    ContentRef = r.VintageContentRef
                }
                Seed = f.Seed
                ProviderId = f.ProviderId
                ProviderVersion = f.ProviderVersion
            }
            ArtifactRef =
                f.Artifact
                |> Option.map (fun a -> {
                    ArtifactId = a.ArtifactId
                    ContentHash = a.ContentHash
                    Format = a.Format
                })
            // A map's keys are data and the encoder sorts them, so the
            // list order recovered here is not load-bearing.
            Diagnostics = f.Diagnostics |> Map.toList
            DiagnosticUnits = f.DiagnosticUnits |> Map.toList
            GateVerdicts =
                f.GateVerdicts
                |> List.map (fun v -> {
                    Name = v.Name
                    Threshold = v.Threshold
                    Unit = v.Unit
                    Direction = toWireDirection v.Direction
                    Observed = v.Observed
                    Passed = v.Passed
                })
            Status = f.Status
            Refusal = f.Refusal |> Option.map (fun r -> ProviderRefused(r.Reason, r.Detail))
            Timing = {
                SubmittedAt = f.Timing.SubmittedAt
                StartedAt = f.Timing.StartedAt
                CompletedAt = f.Timing.CompletedAt
                DurationMs = f.Timing.DurationMs
            }
            Cost = f.Cost |> Option.map (fun c -> { Unit = c.Unit; Amount = c.Amount })
            Annotations = f.Annotations |> Map.toList
            RegisteredAt = f.RegisteredAt
        }

    // ── registry query + page ────────────────────────────────────────

    let toQuery (q: SpecRegistryQuery) : ModelExecutionOutcomeQuery * (string option * int) * QueryResidue =
        {
            SpecHashes = q.SpecHashes
            DatasetVersions = q.Vintages |> List.map datasetKey
            Statuses = q.Statuses
            BatchId = q.BatchId
        },
        (q.Page.Cursor, q.Page.Limit),
        {
            VintageContentRefs = q.Vintages |> List.map _.ContentRef
        }

    let ofQuery
        (f: ModelExecutionOutcomeQuery)
        (cursor: string option, limit: int)
        (r: QueryResidue)
        : SpecRegistryQuery =
        {
            SpecHashes = f.SpecHashes
            Vintages =
                List.map2
                    (fun key contentRef ->
                        let datasetId, version = parseDatasetKey key

                        {
                            DatasetId = datasetId
                            Version = version
                            ContentRef = contentRef
                        })
                    f.DatasetVersions
                    r.VintageContentRefs
            Statuses = f.Statuses
            BatchId = f.BatchId
            Page = { Cursor = cursor; Limit = limit }
        }

    let toPage (p: SpecOutcomePage) : ModelExecutionOutcomePage * OutcomeResidue list =
        let pairs = p.Outcomes |> List.map toOutcome

        {
            Outcomes = pairs |> List.map fst
            NextCursor = p.NextCursor
        },
        pairs |> List.map snd

    let ofPage (f: ModelExecutionOutcomePage) (residues: OutcomeResidue list) : SpecOutcomePage = {
        Outcomes = List.map2 ofOutcome f.Outcomes residues
        NextCursor = f.NextCursor
    }

    // ── score request ────────────────────────────────────────────────

    let toScoreRequest (s: SpecScoreRequest) : ModelExecutionScoreRequest * SpecContentRef option =
        {
            ArtifactKeyHash = s.ArtifactKeyHash
            InputDatasetId = s.Input.DatasetId
            InputVersion = s.Input.Version
            OutputDatasetId = s.OutputDatasetId
        },
        s.Input.ContentRef

    let ofScoreRequest (f: ModelExecutionScoreRequest) (contentRef: SpecContentRef option) : SpecScoreRequest = {
        ArtifactKeyHash = f.ArtifactKeyHash
        Input = {
            DatasetId = f.InputDatasetId
            Version = f.InputVersion
            ContentRef = contentRef
        }
        OutputDatasetId = f.OutputDatasetId
    }

    // ── resolved vintage ─────────────────────────────────────────────

    let toResolvedVintage (r: SpecResolvedVintage) : ModelExecutionDatasetVersion * ResolvedVintageResidue =
        // §5.2 — a resolution that resolves nothing is not an answer, so
        // the content ref is required on this shape.
        let contentRef =
            match r.Ref.ContentRef with
            | Some c -> c
            | None -> failwith "a resolvedVintage must carry a content ref (§5.2)"

        {
            DatasetId = r.Ref.DatasetId
            Version = r.Ref.Version
            RowCount = defaultArg contentRef.RowCount 0L
            Format = contentRef.Format
            ContentHash = contentRef.Hash
            CreatedAt = r.CreatedAt
        },
        {
            IsLatest = r.IsLatest
            RowCountAbsent = Option.isNone contentRef.RowCount
        }

    let ofResolvedVintage (f: ModelExecutionDatasetVersion) (r: ResolvedVintageResidue) : SpecResolvedVintage = {
        Ref = {
            DatasetId = f.DatasetId
            Version = f.Version
            ContentRef =
                Some {
                    Format = f.Format
                    Hash = f.ContentHash
                    RowCount = if r.RowCountAbsent then None else Some f.RowCount
                }
        }
        CreatedAt = f.CreatedAt
        IsLatest = r.IsLatest
    }


// ─── Tests ───────────────────────────────────────────────────────────

[<AutoOpen>]
module private Helpers =

    /// Loaded once, defensively: a corpus that cannot be resolved must
    /// fail as a named test rather than as an exception during module
    /// initialisation, which would take the whole runner down and bury
    /// the reason under five thousand unrelated cases. The failure is
    /// still unconditional — see `tests` at the foot of this file.
    let loadOutcome: Result<Manifest, string> =
        try
            Ok(Manifest.load ())
        with ex ->
            Error ex.Message

    let loaded =
        match loadOutcome with
        | Ok m -> Some m
        | Error _ -> None

    let manifest =
        lazy
            (match loadOutcome with
             | Ok m -> m
             | Error message -> failwith message)

    let vectorsOf (kind: string) =
        match loaded with
        | Some m -> m.Vectors |> List.filter (fun v -> v.Kind = kind)
        | None -> []

    let decoded (v: Vector) =
        match Decode.envelope (Corpus.bytes v.File) with
        | Ok envelope -> envelope
        | Error(cls, refusal) -> failwithf "%s was refused (%s / %A) where it must be accepted" v.Id cls refusal

    let expectBytes (context: string) (expected: byte[]) (actual: byte[]) =
        if expected <> actual then
            Expect.equal (Encoding.UTF8.GetString actual) (Encoding.UTF8.GetString expected) context

    /// Round-trip through the spec model: decode, re-encode, compare
    /// bytes. `§9.1` — the bytes MUST be identical.
    let roundTrip (v: Vector) =
        let original = Corpus.bytes v.File
        expectBytes $"{v.Id} must re-encode to the bytes it was decoded from" original (Encode.bytes (decoded v))

    let recordFieldNames<'T> () =
        FSharpType.GetRecordFields(typeof<'T>, BindingFlags.Public ||| BindingFlags.NonPublic)
        |> Array.map _.Name
        |> List.ofArray

    /// The counter §9.3 asks for: not that everything passed, but that
    /// the expected number of vectors actually ran.
    let executed = HashSet<string>()

    let markExecuted (v: Vector) =
        lock executed (fun () -> executed.Add v.Id |> ignore)

// ── The pin + the corpus itself ──────────────────────────────────────

let private pinTests =
    testList "pin" [
        test "the corpus is present, identifies itself, and matches the pinned digest" {
            let m = manifest.Value

            Expect.equal
                m.Specification
                Pin.specification
                "the corpus must be the specification this harness certifies against"

            Expect.equal
                m.EnvelopeVersion
                Pin.envelopeVersion
                "the wire version must be the one this harness implements"

            Expect.equal
                (Digest.hex m.Bytes)
                Pin.manifestDigest
                $"the corpus has drifted from the pin. This harness is certified against corpus revision {Pin.commit}, and {Corpus.provenance ()}. {Corpus.remedy} To move the pin instead, bump Pin.commit, Pin.manifestDigest and the corpus checkout's ref in .github/workflows/checks.yml together, in a reviewed commit, after reading the corpus diff."
        }

        test "CI checks the corpus out at the pinned revision" {
            // The workflow's checkout and the harness's pin are one
            // revision written twice; this is what keeps them one.
            let workflow =
                Path.Combine(Corpus.repoRoot (), ".github", "workflows", "checks.yml")
                |> File.ReadAllLines
                |> Array.map _.Trim()

            let step =
                workflow
                |> Array.tryFindIndex ((=) "- name: Check out the model-execution conformance corpus")
                |> Option.defaultWith (fun () ->
                    failtest "checks.yml must carry the model-execution corpus checkout step")

            let pinned =
                workflow
                |> Array.skip step
                |> Array.tryFind _.StartsWith("ref:")
                |> Option.map _.Substring("ref:".Length).Trim()
                |> Option.defaultWith (fun () -> failtest "the corpus checkout step must name a ref")

            Expect.equal
                pinned
                Pin.commit
                "CI must check the specification out at the revision the harness pins, never at its head, so a specification change cannot redden this build before it has been read here"
        }

        test "the claimed profile exists and requires every family" {
            let m = manifest.Value

            let required =
                m.Profiles
                |> List.tryFind (fun (name, _) -> name = Pin.profile)
                |> Option.map snd
                |> Option.defaultWith (fun () -> failwithf "the corpus declares no '%s' profile" Pin.profile)

            Expect.equal
                (List.sort required)
                (List.sort m.Families)
                "the executor profile requires every family — certifying a subset is not certifying (§9.2)"
        }

        test "every fixture's bytes match the digest the manifest records" {
            for v in manifest.Value.Vectors do
                Expect.equal (Digest.hex (Corpus.bytes v.File)) v.Sha256 $"{v.Id} has been edited in place"
        }
    ]

// ── round-trip (§9.1) ────────────────────────────────────────────────

let private roundTripTests =
    testList "round-trip" [
        for v in vectorsOf "round-trip" ->
            test v.Id {
                roundTrip v
                markExecuted v
            }
    ]

// ── hash (§9.1, §9.4) ────────────────────────────────────────────────

let private hashTests =
    testList "hash" [
        for v in vectorsOf "hash" ->
            test v.Id {
                roundTrip v

                let digest = Option.get v.Digest

                // An outcome, a snapshot (§5.8) and a scorecard (§5.9)
                // name their fit alike: the manifest's digest is the
                // composite-key address, and so is the hash the document
                // states.
                let expectKeyed (key: SpecCompositeKey) (stated: string) =
                    let recomputed = Digest.contentAddress (Canonical.toBytes (Encode.compositeKey key))

                    Expect.equal recomputed digest "the manifest's digest must be the recomputed composite-key address"

                    Expect.equal
                        stated
                        recomputed
                        "a document whose hash does not equal a recomputation over its own composite key is corrupt (§4.3)"

                match v.Family, (decoded v).Body with
                // §9.4 — a fit-outcome hash vector recomputes the
                // composite-key content address from the document's own
                // composite key.
                | "fit-outcome", BCompositeKey key ->
                    Expect.equal
                        (Digest.contentAddress (Canonical.toBytes (Encode.compositeKey key)))
                        digest
                        "the composite key's content address must be reproducible from the key itself (§4.3)"
                | "fit-outcome", BFitOutcome outcome -> expectKeyed outcome.CompositeKey outcome.CompositeKeyHash
                | "output-snapshot", BOutputSnapshot snapshot ->
                    expectKeyed snapshot.CompositeKey snapshot.CompositeKeyHash
                | "scorecard", BScorecard card -> expectKeyed card.CompositeKey card.CompositeKeyHash
                // §9.4 — a spec-hash vector recomputes the minted
                // specHash from the document's own payload. A different
                // recomputation from the one above, on the same vector
                // kind.
                // Under the rule the document itself names (§7.4): a
                // vector is never recomputed under the other rule.
                | "spec-hash", BFitSubmission submission ->
                    let canonical =
                        match MintingRules.canonicalBytes submission with
                        | Ok bytes -> bytes
                        | Error why -> failtestf "%s: %s" v.Id why

                    Expect.equal
                        (Encoding.UTF8.GetString canonical)
                        (Option.get v.CanonicalPayload)
                        "the intermediate bytes under the rule the vector names must match the corpus's own, so a divergence names where it happened (§9.4)"

                    Expect.equal
                        (Digest.contentAddress canonical)
                        digest
                        "the specHash recomputed under the rule the vector names must match the manifest"

                    Expect.equal
                        submission.SpecHash
                        digest
                        "a conformant submission's specHash is the minting of its own payload (§4.2 rule 5)"
                | family, body -> failwithf "unexpected hash vector %s in family %s: %A" v.Id family body

                markExecuted v
            }
    ]

// ── reject (§9.1) ────────────────────────────────────────────────────

let private rejectTests =
    testList "reject" [
        for v in vectorsOf "reject" ->
            test v.Id {
                let expected = Option.get v.Reject
                let bytes = Corpus.bytes v.File

                if v.Profile = "submitter" then
                    // §2 — a reject vector's profile names the party
                    // that must catch it, and reading it as always
                    // meaning "executor" is the mistake this branch
                    // exists to prevent. The receiving path MUST NOT
                    // refuse this document (§4.2 rule 2); the
                    // submitter's pre-emit check MUST.
                    let received =
                        match Decode.envelope bytes with
                        | Ok e -> e
                        | Error(cls, r) ->
                            failwithf
                                "%s is a submitter's pre-emit obligation and the receiving path is forbidden to check it (§4.2 rule 2), yet it refused with %s / %A"
                                v.Id
                                cls
                                r

                    match received.Body with
                    | BFitSubmission submission ->
                        match SubmitterPreEmit.check submission with
                        | Ok() -> failtestf "%s must be refused before it is ever emitted (§4.2 rule 5)" v.Id
                        | Error(cls, _) -> Expect.equal cls expected "the reject class is normative; the wording is not"
                    | other -> failtestf "%s decoded to an unexpected body: %A" v.Id other
                else
                    match Decode.envelope bytes with
                    | Ok _ -> failtestf "%s must be refused by the receiving path" v.Id
                    | Error(cls, _) -> Expect.equal cls expected "the reject class is normative; the wording is not"

                markExecuted v
            }
    ]

// ── accept (§9.1) — the forward-compatibility vectors ────────────────

let private acceptTests =
    testList "accept" [
        for v in vectorsOf "accept" ->
            test v.Id {
                let received =
                    match Decode.envelope (Corpus.bytes v.File) with
                    | Ok e -> e
                    | Error(cls, r) ->
                        failwithf
                            "%s must not be refused — an implementation that refuses it will break on the next additive change (§9.1): %s / %A"
                            v.Id
                            cls
                            r

                match received.Body, Option.get v.Interpretation with
                | BRefusal(UnrecognisedClass(cls, message)), "unspecified" ->
                    Expect.isNotEmpty
                        cls
                        "the unrecognised class name must be reported so an operator sees an upgrade is available"

                    Expect.isNotEmpty
                        message
                        "whatever human-readable text can be found must be preserved (§5.7.2 rule 2)"
                | body, interpretation -> failtestf "%s: %A does not read as '%s'" v.Id body interpretation

                markExecuted v
            }
    ]

// ── The bridge: the corpus driven through the platform's wire face ───

let private bridgeTests =
    testList "wire-face" [
        test "fit submissions round-trip through the submission record" {
            for v in manifest.Value.Vectors do
                match Decode.envelope (Corpus.bytes v.File) with
                | Ok({ Body = BFitSubmission s } as envelope) ->
                    let forge, residue = Bridge.toSubmission s
                    let back = Bridge.ofSubmission forge residue

                    expectBytes
                        $"{v.Id} must survive the submission record byte-for-byte"
                        (Corpus.bytes v.File)
                        (Encode.bytes {
                            envelope with
                                Body = BFitSubmission back
                        })
                | _ -> ()
        }

        test "batches round-trip through the batch record, order preserved" {
            let v = manifest.Value.Vectors |> List.find (fun x -> x.Id = "fit-submission/batch")
            let envelope = decoded v

            match envelope.Body with
            | BFitSubmissionBatch b ->
                let forge, residues = Bridge.toBatch b
                let back = Bridge.ofBatch forge residues

                // §5.3 — the submission list is the one list that is not
                // sorted, because the receipt indexes into it.
                Expect.equal
                    (back.Submissions |> List.map _.Seed)
                    (b.Submissions |> List.map _.Seed)
                    "an emitter that sorts the submission list renumbers the submitter's own work"

                expectBytes
                    "the batch must survive the batch record byte-for-byte"
                    (Corpus.bytes v.File)
                    (Encode.bytes {
                        envelope with
                            Body = BFitSubmissionBatch back
                    })
            | other -> failtestf "unexpected body: %A" other
        }

        test "receipts round-trip through the receipt record" {
            let v =
                manifest.Value.Vectors |> List.find (fun x -> x.Id = "fit-submission/receipt")

            let envelope = decoded v

            match envelope.Body with
            | BSubmissionReceipt r ->
                let forge, residue = Bridge.toReceipt r
                let back = Bridge.ofReceipt forge residue

                // §5.3 — accepted and rejected must partition the
                // submitted indices exactly.
                Expect.equal
                    (List.length back.Accepted + List.length back.Rejected)
                    back.ItemCount
                    "accepted and rejected must partition the submitted indices exactly"

                expectBytes
                    "the receipt must survive the receipt record byte-for-byte"
                    (Corpus.bytes v.File)
                    (Encode.bytes {
                        envelope with
                            Body = BSubmissionReceipt back
                    })
            | other -> failtestf "unexpected body: %A" other
        }

        test "outcomes round-trip through the outcome record" {
            for v in manifest.Value.Vectors |> List.filter (fun x -> x.Kind <> "reject") do
                match Decode.envelope (Corpus.bytes v.File) with
                | Ok({ Body = BFitOutcome o } as envelope) ->
                    let forge, residue = Bridge.toOutcome o
                    let back = Bridge.ofOutcome forge residue

                    expectBytes
                        $"{v.Id} must survive the outcome record byte-for-byte"
                        (Corpus.bytes v.File)
                        (Encode.bytes {
                            envelope with
                                Body = BFitOutcome back
                        })
                | _ -> ()
        }

        test "queries and pages round-trip through the query and page records" {
            for v in manifest.Value.Vectors |> List.filter (fun x -> x.Kind <> "reject") do
                match Decode.envelope (Corpus.bytes v.File) with
                | Ok({ Body = BRegistryQuery q } as envelope) ->
                    let forge, paging, residue = Bridge.toQuery q
                    let back = Bridge.ofQuery forge paging residue

                    expectBytes
                        $"{v.Id} must survive the query record byte-for-byte"
                        (Corpus.bytes v.File)
                        (Encode.bytes {
                            envelope with
                                Body = BRegistryQuery back
                        })
                | Ok({ Body = BOutcomePage p } as envelope) ->
                    let forge, residues = Bridge.toPage p
                    let back = Bridge.ofPage forge residues

                    // §5.5 — pagination is by a value that exists before
                    // the outcome is stored and never changes.
                    Expect.equal
                        (back.Outcomes |> List.map _.CompositeKeyHash)
                        (back.Outcomes |> List.map _.CompositeKeyHash |> List.sortWith Canonical.ordinal)
                        "a page's outcomes are sorted ordinally ascending by composite-key hash"

                    expectBytes
                        $"{v.Id} must survive the page record byte-for-byte"
                        (Corpus.bytes v.File)
                        (Encode.bytes {
                            envelope with
                                Body = BOutcomePage back
                        })
                | _ -> ()
        }

        test "score requests round-trip through the score-request record" {
            let v =
                manifest.Value.Vectors |> List.find (fun x -> x.Id = "score-request/request")

            let envelope = decoded v

            match envelope.Body with
            | BScoreRequest s ->
                let forge, residue = Bridge.toScoreRequest s
                let back = Bridge.ofScoreRequest forge residue

                expectBytes
                    "the score request must survive the score-request record byte-for-byte"
                    (Corpus.bytes v.File)
                    (Encode.bytes {
                        envelope with
                            Body = BScoreRequest back
                    })
            | other -> failtestf "unexpected body: %A" other
        }

        test "resolved vintages round-trip through the dataset-version record" {
            let v = manifest.Value.Vectors |> List.find (fun x -> x.Id = "vintage-ref/resolved")
            let envelope = decoded v

            match envelope.Body with
            | BResolvedVintage r ->
                let forge, residue = Bridge.toResolvedVintage r
                let back = Bridge.ofResolvedVintage forge residue

                expectBytes
                    "the resolved vintage must survive the dataset-version record byte-for-byte"
                    (Corpus.bytes v.File)
                    (Encode.bytes {
                        envelope with
                            Body = BResolvedVintage back
                    })
            | other -> failtestf "unexpected body: %A" other
        }

        test "every refusal class the platform models round-trips through its refusal DU" {
            let mutable mapped = 0

            for v in
                manifest.Value.Vectors
                |> List.filter (fun x -> x.Family = "refusal" && x.Kind = "round-trip") do
                let envelope = decoded v

                match envelope.Body with
                | BRefusal r ->
                    match Bridge.toRefusal r with
                    | Some(forge, residue) ->
                        mapped <- mapped + 1

                        expectBytes
                            $"{v.Id} must survive the refusal DU byte-for-byte"
                            (Corpus.bytes v.File)
                            (Encode.bytes {
                                envelope with
                                    Body = BRefusal(Bridge.ofRefusal forge residue)
                            })
                    | None ->
                        Expect.contains
                            Bridge.unmappedRefusalClasses
                            (Bridge.refusalClassName r)
                            $"{v.Id} has no case in the platform's refusal DU and is not declared as a known gap"
                | other -> failtestf "unexpected body: %A" other

            Expect.equal
                mapped
                (List.length (
                    manifest.Value.Vectors
                    |> List.filter (fun x -> x.Family = "refusal" && x.Kind = "round-trip")
                 )
                 - List.length Bridge.unmappedRefusalClasses)
                "the mapped and unmapped refusal classes must account for every class in the closed vocabulary"
        }

        test "the families the wire face does not carry are declared, never skipped" {
            let uncarried =
                manifest.Value.Vectors
                |> List.choose (fun v ->
                    match Decode.envelope (Corpus.bytes v.File) with
                    | Ok { Body = BOutputSnapshot _ }
                    | Ok { Body = BScorecard _ } -> Some v.Family
                    | _ -> None)
                |> List.distinct
                |> List.sort

            Expect.equal
                uncarried
                (List.sort Bridge.uncarriedFamilies)
                "a family whose documents no wire record carries must be declared in Bridge.uncarriedFamilies, and a declared one must still be in the corpus"
        }

        test "the platform never emits a malformed provider refusal (§5.7.1, §2)" {
            // The executor's pre-emit obligation: no request path receives
            // a refusal, so the party that would emit a malformed one is
            // the only one placed to catch it. The platform's refusal is
            // stated in prose, and crosses with a reason it fixes.
            Expect.isTrue
                (Registry.isLexical ModelExecutionProviderRefusal.Unstated)
                "the reason the platform emits obeys the lexical rule"

            let emitted =
                ModelExecutionRefusal.ProviderRefused(
                    ModelExecutionProviderRefusal.ofStatement "Input outside the fitted range."
                )

            let document: SpecEnvelope = {
                EnvelopeVersion = Pin.envelopeVersion
                Kind = "refusal"
                Body = BRefusal(Bridge.ofRefusal emitted Bridge.emptyRefusalResidue)
            }

            match Decode.envelope (Encode.bytes document) with
            | Ok {
                     Body = BRefusal(ProviderRefused(reason, detail))
                 } ->
                Expect.equal reason ModelExecutionProviderRefusal.Unstated "the reason is the stable identifier"
                Expect.equal detail "Input outside the fitted range." "the provider's prose is the detail, unchanged"
            | other -> failtestf "the platform's provider refusal must be a conformant document: %A" other
        }

        test "no document carries a scope, tenant or user identifier (§6.2)" {
            // A wire-supplied scope is an impersonation primitive. This
            // is asserted over the corpus rather than assumed, because
            // the platform's own dataset-version key embeds a scope and
            // the bridge has to compose one without it.
            let banned = [ "scopeId"; "tenantId"; "teamId"; "userId"; "principal" ]

            for v in manifest.Value.Vectors do
                let text = Encoding.UTF8.GetString(Corpus.bytes v.File)

                for token in banned do
                    Expect.isFalse
                        (text.Contains($"\"{token}\"", StringComparison.Ordinal))
                        $"{v.Id} carries a '{token}' member, which §6.2 forbids"
        }
    ]

// ── The opaque-hash posture (§4.2), certified end to end ─────────────

let private opaqueHashTests =
    testList "opaque-spec-hash" [
        test "the platform stores exactly the hash it was handed, never a re-derivation" {
            let vectors =
                manifest.Value.Vectors |> List.filter (fun v -> v.Family = "spec-hash")

            Expect.isNonEmpty vectors "the spec-hash family must be present"

            for v in vectors do
                match (decoded v).Body with
                | BFitSubmission submission ->
                    let forge, _ = Bridge.toSubmission submission

                    Expect.equal
                        forge.SpecHash
                        submission.SpecHash
                        $"{v.Id}: the submission record must key by the value it was handed (§4.2 rule 1)"
                | other -> failtestf "%s decoded to an unexpected body: %A" v.Id other
        }

        test "a hash minted over the wrong bytes crosses the receiving path unchanged and unrefused" {
            // The reject vector of the spec-hash family: a well-formed
            // content address over the WRONG bytes. Nothing downstream is
            // permitted to notice (§4.2 rule 2), which is exactly why it
            // is a submitter's pre-emit obligation. Both halves are
            // asserted here on one document, because either alone reads
            // as the opposite posture.
            let v =
                manifest.Value.Vectors
                |> List.find (fun x -> x.Id = "spec-hash/reject-raw-bytes-minted")

            let envelope = decoded v

            match envelope.Body with
            | BFitSubmission submission ->
                let forge, _ = Bridge.toSubmission submission

                Expect.equal
                    forge.SpecHash
                    submission.SpecHash
                    "the wrong hash is stored verbatim: correcting it would re-key someone else's fit"

                Expect.notEqual
                    forge.SpecHash
                    (Minting.mint submission.SpecPayload)
                    "this vector's whole point is that the declared hash is NOT the minting of its payload"

                match SubmitterPreEmit.check submission with
                | Ok() -> failtest "the submitter's pre-emit check must catch what nothing downstream may"
                | Error(cls, _) -> Expect.equal cls "submission-spec-hash-non-canonical" "the reject class is normative"
            | other -> failtestf "unexpected body: %A" other
        }

        test "the pre-emit check accepts a correctly-minted submission and an unregistered algorithm" {
            match (decoded (manifest.Value.Vectors |> List.find (fun x -> x.Id = "spec-hash/canonical-form"))).Body with
            | BFitSubmission submission ->
                Expect.isOk (SubmitterPreEmit.check submission) "a correctly-minted submission must not be refused"

                // §7.4 — a submitter whose rendering is outside the
                // registered rule's domain names its own identifier, and
                // interop is then bounded by agreement between
                // submitters. That is a supported posture, not a defect.
                Expect.isOk
                    (SubmitterPreEmit.check {
                        submission with
                            SpecHashAlgorithm = "unregistered-submitter-rule-v0"
                            SpecHash = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
                    })
                    "an unregistered minting rule carries no obligation this check can express"
            | other -> failtestf "unexpected body: %A" other
        }

        test "two renderings of one specification mint one identity" {
            // §4.2 rule 3 made observable, and the reason the spec-hash
            // family exists at all.
            let payloadOf id =
                match (decoded (manifest.Value.Vectors |> List.find (fun x -> x.Id = id))).Body with
                | BFitSubmission s -> s.SpecPayload
                | other -> failwithf "unexpected body: %A" other

            let canonical = payloadOf "spec-hash/canonical-form"
            let permuted = payloadOf "spec-hash/permuted-form"

            Expect.notEqual canonical permuted "the two renderings must differ on the wire"

            Expect.equal
                (Minting.mint permuted)
                (Minting.mint canonical)
                "a canonicalisation that depends on authoring order breaks the composite key silently"
        }
    ]

// ── The spec-hash family, partitioned by minting rule (§7.4, §9.4) ───

let private mintingRuleTests =
    testList "spec-hash-rules" [
        test "every spec-hash vector names a rule this harness partitions, and the partition is reported" {
            let byRule =
                manifest.Value.Vectors
                |> List.filter (fun v -> v.Family = "spec-hash")
                |> List.map (fun v ->
                    match (decoded v).Body with
                    | BFitSubmission submission -> submission.SpecHashAlgorithm, v.Id
                    | other -> failtestf "%s decoded to an unexpected body: %A" v.Id other)
                |> List.groupBy fst
                |> List.map (fun (rule, vectors) -> rule, List.map snd vectors)

            for rule, ids in byRule do
                let handling =
                    match MintingRules.tryFind rule with
                    | Some MintingSupport.Minted -> "minted here (§4.5)"
                    | Some(MintingSupport.CarriageOnly why) -> $"certified as carriage only: {why}"
                    | None -> "NO recomputation defined"

                printfn "model-execution conformance: spec-hash rule '%s': %d vector(s), %s" rule ids.Length handling

            let unknown =
                byRule
                |> List.filter (fun (rule, _) -> Option.isNone (MintingRules.tryFind rule))

            Expect.isEmpty
                unknown
                "a vector under a rule this harness does not partition is neither run nor skipped: the change that moves the pin decides how the rule is certified"

            for rule, _ in MintingRules.registered do
                Expect.isTrue
                    (byRule |> List.exists (fst >> (=) rule))
                    $"the corpus carries no vector under '{rule}': a rule nothing exercises is certified by nothing"
        }

        test "running a carriage-only vector under the other rule would go red" {
            // The partition is load-bearing only if the two rules disagree
            // somewhere in the corpus: the specification says they write
            // numbers differently, and a vector whose §4.5 minting differs
            // from its digest is that disagreement made observable.
            let disagreeing =
                manifest.Value.Vectors
                |> List.filter (fun v -> v.Family = "spec-hash" && v.Kind = "hash")
                |> List.filter (fun v ->
                    match (decoded v).Body with
                    | BFitSubmission submission ->
                        (match MintingRules.tryFind submission.SpecHashAlgorithm with
                         | Some(MintingSupport.CarriageOnly _) -> true
                         | _ -> false)
                        && Minting.mint submission.SpecPayload <> Option.get v.Digest
                    | _ -> false)

            Expect.isNonEmpty
                disagreeing
                "no carriage-only vector distinguishes its rule from §4.5, so a harness running every vector under §4.5 would read exactly as green as this one"
        }

        test "the pinned revision is read from a clone's history, and only from one that contains it" {
            // A throwaway clone: the corpus at revision A, then moved on
            // to revision B. Read at A, the corpus is A's bytes; a
            // revision the clone does not contain, or a digest the bytes
            // at the revision do not have, is refused by name.
            use clone = TempDir.create "model-execution-history"
            let root = clone.Path
            let fixtures = clone.Sub "wire-fixtures"

            let run arguments =
                match Corpus.git root ([ "-c"; "core.autocrlf=false" ] @ arguments) with
                | Ok out -> Encoding.UTF8.GetString(out).Trim()
                | Error why -> failtest why

            let commit message =
                run [ "add"; "-A" ] |> ignore

                run [
                    "-c"
                    "user.name=t"
                    "-c"
                    "user.email=t@example.invalid"
                    "-c"
                    "commit.gpgsign=false"
                    "commit"
                    "-q"
                    "-m"
                    message
                ]
                |> ignore

                run [ "rev-parse"; "HEAD" ]

            run [ "init"; "-q" ] |> ignore

            let pinned =
                UTF8Encoding(false).GetBytes """{"specification":"model-execution-wire","at":"A"}"""

            File.WriteAllBytes(Path.Combine(fixtures, "manifest.json"), pinned)
            File.WriteAllText(Path.Combine(root, "README.md"), "outside the corpus")
            let a = commit "A"

            File.WriteAllText(
                Path.Combine(fixtures, "manifest.json"),
                """{"specification":"model-execution-wire","at":"B"}"""
            )

            commit "B" |> ignore

            match Corpus.readAt fixtures a (Digest.hex pinned) with
            | Error why -> failtestf "the clone contains revision A and must yield it: %s" why
            | Ok dir ->
                Expect.equal
                    (File.ReadAllBytes(Path.Combine(dir, "manifest.json")))
                    pinned
                    "the corpus read at the revision is that revision's bytes, not the working tree's"

                Expect.isFalse
                    (File.Exists(Path.Combine(dir, "README.md")))
                    "only the corpus directory is read, never the rest of the clone"

            match Corpus.readAt fixtures a (String('0', 64)) with
            | Ok _ -> failtest "bytes at the revision that do not hash to the pinned digest must be refused"
            | Error why -> Expect.stringContains why "the two pins disagree" "the refusal names the disagreement"

            match Corpus.readAt fixtures (String('1', 40)) (Digest.hex pinned) with
            | Ok _ -> failtest "a revision the clone does not contain must be refused"
            | Error why -> Expect.stringContains why "does not contain" "the refusal names the missing revision"
        }
    ]

// ── The carry-gap inventory (drift policy) ───────────────────────────

let private carryGapTests =
    testList "carry-gap-inventory" [
        // These pins do not describe the specification; they describe
        // THIS platform's wire records. A record widened or narrowed
        // elsewhere fails here, and its author decides deliberately
        // whether the change closes a gap the residue above records.
        test "the submission record's fields are the ones the bridge maps" {
            Expect.equal
                (recordFieldNames<ModelExecutionFitSubmission> ())
                [
                    "DatasetId"
                    "DatasetVersion"
                    "SpecPayload"
                    "SpecHash"
                    "SpecHashAlgorithm"
                    "ProviderKind"
                    "Seed"
                    "Gates"
                    "SubmitterClass"
                ]
                "the submission record moved — re-derive SubmissionResidue against the specification's fitSubmission"
        }

        test "the outcome record's fields are the ones the bridge maps" {
            Expect.equal
                (recordFieldNames<ModelExecutionOutcome> ())
                [
                    "CompositeKeyHash"
                    "SpecHash"
                    "DatasetVersion"
                    "Seed"
                    "ProviderId"
                    "ProviderVersion"
                    "Artifact"
                    "Diagnostics"
                    "DiagnosticUnits"
                    "GateVerdicts"
                    "Status"
                    "Timing"
                    "Cost"
                    "Annotations"
                    "RegisteredAt"
                    "Refusal"
                ]
                "the outcome record moved — re-derive OutcomeResidue against the specification's fitOutcome"

            Expect.equal
                (recordFieldNames<ModelExecutionProviderRefusal> ())
                [ "Reason"; "Detail" ]
                "the provider-refusal record moved — re-derive the refusal and outcome bridges against §5.7.1's providerRefused"

            // The artifact-ref, timing and cost records are pinned for
            // exactly the reason the ones above are. An optional
            // artifact whose reference silently grew a member, or a timing
            // that quietly lost one, would otherwise change what this
            // harness certifies without changing anything it checks.
            Expect.equal
                (recordFieldNames<ModelExecutionArtifactRef> ())
                [ "ArtifactId"; "ContentHash"; "Format" ]
                "the artifact-ref record moved"

            Expect.equal
                (recordFieldNames<ModelExecutionTiming> ())
                [ "SubmittedAt"; "StartedAt"; "CompletedAt"; "DurationMs" ]
                "the timing record moved"

            Expect.equal (recordFieldNames<ModelExecutionCost> ()) [ "Unit"; "Amount" ] "the cost record moved"
        }

        test "the gate and verdict records carry the unit the gate rule compares" {
            // Each is pinned: a unit dropped from either would put §5.3's
            // units back in a residue, or nowhere.
            Expect.equal
                (recordFieldNames<ModelExecutionGate> ())
                [ "Name"; "Threshold"; "Unit"; "Direction" ]
                "the gate record moved — re-derive the submission bridge against the specification's gate"

            Expect.equal
                (recordFieldNames<ModelExecutionGateVerdict> ())
                [ "Name"; "Threshold"; "Unit"; "Direction"; "Observed"; "Passed" ]
                "the verdict record moved — re-derive the outcome and refusal bridges against the specification's gateVerdict"
        }

        test "the receipt, query, page, score-request and dataset-version records are the ones the bridge maps" {
            Expect.equal
                (recordFieldNames<ModelExecutionReceipt> ())
                [ "BatchId"; "ItemCount"; "Jobs"; "EnqueueFailures" ]
                "the receipt record moved"

            Expect.equal
                (recordFieldNames<ModelExecutionOutcomeQuery> ())
                [ "SpecHashes"; "DatasetVersions"; "Statuses"; "BatchId" ]
                "the query record moved"

            Expect.equal
                (recordFieldNames<ModelExecutionOutcomePage> ())
                [ "Outcomes"; "NextCursor" ]
                "the page record moved"

            Expect.equal
                (recordFieldNames<ModelExecutionScoreRequest> ())
                [ "ArtifactKeyHash"; "InputDatasetId"; "InputVersion"; "OutputDatasetId" ]
                "the score-request record moved"

            Expect.equal
                (recordFieldNames<ModelExecutionDatasetVersion> ())
                [ "DatasetId"; "Version"; "RowCount"; "Format"; "ContentHash"; "CreatedAt" ]
                "the dataset-version record moved"
        }

        test "the refusal DU has a case for every class in the closed vocabulary" {
            let cases =
                FSharpType.GetUnionCases typeof<ModelExecutionRefusal>
                |> Array.map _.Name
                |> Set.ofArray

            Expect.equal
                cases
                (Set.ofList [
                    "SubstrateDisabled"
                    "ScopeUnavailable"
                    "Forbidden"
                    "UnknownProvider"
                    "InvalidSubmission"
                    "NotFound"
                    "InvalidQuery"
                    "ScoreRefused"
                    "BudgetDenied"
                    "EnvelopeVersionMismatch"
                    "UnknownDocumentKind"
                    "GateFailed"
                    "PolicyRefused"
                    "StorageFailure"
                    "Unexpected"
                    "GateUnitMismatch"
                    "ProviderRefused"
                ])
                "the refusal DU moved — re-derive Bridge.unmappedRefusalClasses against §5.7.1"

            Expect.isEmpty
                Bridge.unmappedRefusalClasses
                "every registered class has a case; an entry here is a class the DU stopped covering"
        }

        test "every class the specification registers is expressed by the platform's DU or declared as a gap" {
            // The pin above is over the DU's own case names, which are the
            // platform's words. This one is over the SPECIFICATION's, via
            // the bridge — so a class registered against §5.7.1 that the
            // platform has no case for fails here by name, rather than
            // being noticed only when a corpus vector happens to carry it.
            //
            // `UnrecognisedClass` is excluded because it is not a
            // registered class at all: it is the reader's synthesis for one
            // that is not registered (§5.7.2 rule 2), and having no case
            // for it is the rule being obeyed, not a gap.
            let registered: SpecRefusal list = [
                EnvelopeVersionMismatch(1, [ 1 ])
                UnknownDocumentKind("x", [])
                InvalidSubmission "r"
                InvalidQuery "r"
                UnknownProvider("k", [])
                BudgetDenied(1.0, 0.0, "u")
                GateFailed []
                PolicyRefused "r"
                ScopeUnavailable
                Forbidden "r"
                NotFound("outcome", "id")
                SubstrateUnavailable "s"
                ScoreRefused("not-approved", "d")
                StorageFailure "r"
                Unspecified "m"
                GateUnitMismatch("rmse", Some "g", Some "kg")
                ProviderRefused("seed-not-supported", "d")
            ]

            for r in registered do
                let cls = Bridge.refusalClassName r

                if List.contains cls Bridge.unmappedRefusalClasses then
                    Expect.isNone (Bridge.toRefusal r) $"'{cls}' is declared as a gap and must not be silently mapped"
                else
                    Expect.isSome
                        (Bridge.toRefusal r)
                        $"'{cls}' is registered by §5.7.1 and the platform's DU cannot express it"

            // A declared gap names a registered class, never a stale one.
            for cls in Bridge.unmappedRefusalClasses do
                Expect.contains
                    (registered |> List.map Bridge.refusalClassName)
                    cls
                    $"'{cls}' is declared as a gap but is not a registered class"
        }
    ]

// ── §9.3 — the two things the corpus asks of a harness ───────────────

let private nonVacuityTests =
    testList "non-vacuity" [
        test "the number of vectors executed equals the number the manifest enumerates" {
            // Not that they all passed — that the expected count ran.
            Expect.equal
                (executed.Count)
                (List.length manifest.Value.Vectors)
                "a green run that exercised nothing looks exactly like a green run that exercised everything (§9.3)"
        }

        test "a mutated document makes this harness go red" {
            // Mutations, one per arm, each proving a
            // different arm can fail. Without this the suite is a
            // decoration.
            let original = Corpus.bytes "envelope/v1.json"

            // 1. Insignificant whitespace: the document decodes to the
            //    same value and re-encodes to different bytes.
            let padded =
                Encoding.UTF8.GetBytes("{ " + Encoding.UTF8.GetString(original).Substring 1)

            let reencoded =
                match Decode.envelope padded with
                | Ok e -> Encode.bytes e
                | Error(cls, _) -> failwithf "the padded document should still decode, not refuse with %s" cls

            Expect.notEqual reencoded padded "a round-trip comparison that tolerates whitespace certifies nothing"

            // 2. A mutated payload must not mint the recorded digest.
            let hashVector =
                manifest.Value.Vectors |> List.find (fun v -> v.Id = "spec-hash/canonical-form")

            match (decoded hashVector).Body with
            | BFitSubmission s ->
                let mutated = s.SpecPayload.Replace("linear", "quadratic")
                Expect.notEqual mutated s.SpecPayload "the mutation must actually change the payload"

                Expect.notEqual
                    (Minting.mint mutated)
                    (Option.get hashVector.Digest)
                    "a minting check that survives a changed payload is not a minting check"
            | other -> failtestf "unexpected body: %A" other

            // 3. A reject vector repaired must stop being refused, so
            //    "refused" is not a reader that refuses everything.
            let repaired =
                Encoding.UTF8
                    .GetString(Corpus.bytes "fit-submission/reject-gate-direction.json")
                    .Replace("greaterThan", "atLeast")
                |> Encoding.UTF8.GetBytes

            Expect.isOk (Decode.envelope repaired) "the reject arm must distinguish the defect from the document"

            // 4. The same for §5.3's gate rule: the verdict restated in its
            //    diagnostic's unit stops being refused.
            let agreed =
                Encoding.UTF8
                    .GetString(Corpus.bytes "fit-outcome/reject-gate-unit-mismatch.json")
                    .Replace("\"unit\":\"g\"", "\"unit\":\"kg\"")
                |> Encoding.UTF8.GetBytes

            Expect.isOk (Decode.envelope agreed) "the gate-unit arm must distinguish the mismatch from the document"

            // 5. The same for §5.4's refusal rule: the refusal on a failed
            //    outcome stops being refused once the status says refused.
            let refused =
                Encoding.UTF8
                    .GetString(Corpus.bytes "fit-outcome/reject-refusal-on-failed.json")
                    .Replace("\"status\":\"failed\"", "\"status\":\"refused\"")
                |> Encoding.UTF8.GetBytes

            Expect.isOk (Decode.envelope refused) "the refusal arm must distinguish the mismatch from the document"
        }

        test "the unit reader accepts canonical unit text and names the canonical text of what is not (§3.5)" {
            // The unit reject vectors pass for a reader that refuses
            // everything; this is what rules that reader out, and it uses
            // the specification's own worked examples.
            for text in
                [
                    "1"
                    "kg"
                    "c[GBP]"
                    "kg.m/s2"
                    "/min"
                    "k[GBP]"
                    "mL"
                    "[in_i]2"
                    "N.m"
                    "mg/dL"
                ] do
                Expect.isNone (UnitText.violation text) $"'{text}' is canonical unit text"

            for text, written in [ "s-1", "/s"; "m.kg", "kg.m"; "m.m", "m2"; "ml", "mL"; "kg/(m.s2)", "kg/m/s2" ] do
                Expect.stringContains
                    (defaultArg (UnitText.violation text) "")
                    $"'{written}'"
                    $"'{text}' parses and is not canonical; its unit is written '{written}'"

            for text in [ "kg m"; "kilogram"; "kmin"; "10*3"; "Cel"; "[CFU]"; "{beats}/min"; "" ] do
                Expect.isSome (UnitText.violation text) $"'{text}' is not unit text"
        }
    ]

let tests =
    match loadOutcome with
    | Error message ->
        // Deliberately one loud, unconditional failure rather than a
        // skip: a conformance run without its corpus certifies nothing.
        testList "model-execution-spec-conformance" [
            test "the conformance corpus must be resolvable" { failtest message }
        ]
    | Ok _ ->

        testList "model-execution-spec-conformance" [
            pinTests
            roundTripTests
            hashTests
            rejectTests
            acceptTests
            bridgeTests
            opaqueHashTests
            mintingRuleTests
            carryGapTests
            // Last: it counts what the arms above executed.
            nonVacuityTests
        ]