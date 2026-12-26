// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.RAG.CitationNormaliser

open System
open ToolUp.Platform.VectorKnowledgeTypes

// ─── Citation normaliser ─────────────────────────────────────────────
//
// Post-stream pass that reconciles the model's emitted citations
// against the per-turn `RetrievedSource` list. Drift variants the
// model often emits in place of the prompted `[¹]` / `[²]` / …
// markers — `(1)`, `(¹)`, `[1]`, `[¹]`, `²`, `Source 1`, `^1` — are
// normalised to the canonical superscript shape when the digit binds
// to a real retrieved source. Variants whose digit is 0 or exceeds
// the retrieved count are phantoms; per the active `RagCitationPolicy`
// the pass either leaves them (`Off`), tags them `[unverified]`
// (`Strict`), or strips them (`LenientNormalise`, iterating to a
// fixpoint so deletion-coalesced markers cannot form a surviving
// phantom).
//
// Operates on text only — tool-call segments, JSON payloads, and
// the assistant's structured fields are untouched. The normaliser
// is pure: input string + sources + policy → output string +
// counters; no side effects, safe to call from any pipeline
// position. Telemetry emission is the caller's responsibility.

/// Deployment-level citation handling policy. Applied per turn
/// against the retrieved-source list.
type RagCitationPolicy =
    /// Default. Normalise valid digits onto `[¹]`; mark `[unverified]`
    /// for out-of-range or zero digits.
    | Strict
    /// Normalise valid digits and strip phantom markers from prose.
    | LenientNormalise
    /// No post-processing — pass text through untouched.
    | Off

/// Action taken on a single recognised drift variant. Carries
/// enough detail for audit emission per-event: which substring the
/// model emitted, which 1-based digit it referenced, and what the
/// normaliser did with it.
type CitationAction =
    /// Variant normalised onto the canonical `[¹]` / `[²]` / … marker
    /// because the digit binds to a real retrieved-source index.
    | NormalisedToCanonical of sourceIndex: int
    /// Variant stripped (replaced with empty string) under
    /// `LenientNormalise` because the digit didn't bind.
    | StrippedPhantom
    /// Variant replaced with the `[unverified]` tag under `Strict`
    /// because the digit didn't bind. Counted as both a strip and a
    /// tag in aggregate counters.
    | UnverifiedTagged

/// One recognised drift variant + the action the normaliser took.
/// Emitted per-event so audit / dev-endpoint telemetry can attribute
/// behaviour to a specific token rather than a turn-level aggregate.
/// Wire-shape friendly: every field is a primitive or an integer so
/// the JSON payload renders cleanly in `IAuditLog` / dev-endpoint
/// snapshots.
type CitationEvent = {
    /// Exact substring the regex matched — e.g. "(1)", "Source 2",
    /// "²", "^3". Useful for operators correlating model behaviour
    /// with prompt-engineering changes.
    Variant: string
    /// 1-based digit parsed out of the variant.
    Digit: int
    /// What the normaliser did with this match.
    Action: CitationAction
}

/// Counters returned alongside the rewritten text. Callers wire
/// these into audit / dev-endpoint telemetry. `Events` carries the
/// per-event detail; the aggregate counters (`Normalisations` /
/// `Strips` / `UnverifiedTags`) are derived sums kept for
/// backwards-compat with pre-event callers.
type NormaliseResult = {
    Text: string
    Events: CitationEvent list
    Normalisations: int
    Strips: int
    UnverifiedTags: int
}

module NormaliseResult =
    let identity (text: string) : NormaliseResult = {
        Text = text
        Events = []
        Normalisations = 0
        Strips = 0
        UnverifiedTags = 0
    }

// ─── Canonical superscript markers ───────────────────────────────────

/// Render the canonical citation marker for the 1-based source
/// index. Matches `RAGPromptBuilder.formatMatch` — single-digit
/// indices get the unicode superscript; double-digit fall back to
/// `[10]`, `[11]`, …
let canonicalMarker (sourceIndex1based: int) : string =
    if sourceIndex1based < 1 then
        sprintf "[%d]" sourceIndex1based
    else
        let supers = [| '¹'; '²'; '³'; '⁴'; '⁵'; '⁶'; '⁷'; '⁸'; '⁹' |]

        if sourceIndex1based <= 9 then
            sprintf "[%c]" supers[sourceIndex1based - 1]
        else
            sprintf "[%d]" sourceIndex1based

/// The literal `[unverified]` inline tag the renderer treats as a
/// muted-red badge.
[<Literal>]
let UnverifiedTag = "[unverified]"

// ─── Pure character-level normaliser kernel ──────────────────────────

module internal CitationNormaliserKernel =
    type KernelEvent = {
        Variant: string
        Digit: bigint
        Action: CitationAction
    }

    type KernelResult = {
        Text: string
        Events: KernelEvent list
        Normalisations: int
        Strips: int
        UnverifiedTags: int
    }

    type ParsedDigits = {
        Chars: char list
        Val: bigint
        Rest: char list
    }

    type WsSplit = { Ws: char list; Rest: char list }

    type MatchedToken = {
        Raw: char list
        Digit: bigint
        AlreadyCanonical: bool
        Rest: char list
    }

    type TokenDisposition = {
        Replacement: char list
        Event: KernelEvent option
        Stripped: bool
    }

    type ScanPassOut = {
        Chars: char list
        Events: KernelEvent list
        Stripped: bool
    }

    /// Exact `.NET` `System.Char.IsWhiteSpace` predicate across all 65,536
    /// UTF-16 code units (the 25 Unicode whitespace code points in BMP).
    let isWs (c: char) : bool =
        let n = int c

        (n >= 9 && n <= 13)
        || n = 32
        || n = 133
        || n = 160
        || n = 5760
        || (n >= 8192 && n <= 8202)
        || n = 8232
        || n = 8233
        || n = 8239
        || n = 8287
        || n = 12288

    let superscriptToDigit (c: char) : int option =
        match c with
        | '¹' -> Some 1
        | '²' -> Some 2
        | '³' -> Some 3
        | '⁴' -> Some 4
        | '⁵' -> Some 5
        | '⁶' -> Some 6
        | '⁷' -> Some 7
        | '⁸' -> Some 8
        | '⁹' -> Some 9
        | _ -> None

    let digitToSuperscript (d: int) : char =
        match d with
        | 1 -> '¹'
        | 2 -> '²'
        | 3 -> '³'
        | 4 -> '⁴'
        | 5 -> '⁵'
        | 6 -> '⁶'
        | 7 -> '⁷'
        | 8 -> '⁸'
        | _ -> '⁹'

    let asciiDigitVal (c: char) : int option =
        match c with
        | '0' -> Some 0
        | '1' -> Some 1
        | '2' -> Some 2
        | '3' -> Some 3
        | '4' -> Some 4
        | '5' -> Some 5
        | '6' -> Some 6
        | '7' -> Some 7
        | '8' -> Some 8
        | '9' -> Some 9
        | _ -> None

    let isAsciiDigitChar (c: char) : bool = (asciiDigitVal c).IsSome
    let isSuperscriptChar (c: char) : bool = (superscriptToDigit c).IsSome

    let isNumericChar (c: char) : bool =
        isAsciiDigitChar c || isSuperscriptChar c

    let isAsciiWord (c: char) : bool =
        let n = int c
        (n >= 48 && n <= 57) || (n >= 65 && n <= 90) || (n >= 97 && n <= 122) || n = 95

    let countNumericChars (cs: char list) : int =
        let mutable n = 0

        for c in cs do
            if isNumericChar c then
                n <- n + 1

        n

    let posToDigits (n: bigint) : char list = (string n) |> Seq.toList

    let canonicalMarkerChars (idx: int) : char list =
        if idx <= 9 then
            [ '['; digitToSuperscript idx; ']' ]
        else
            '[' :: (posToDigits (bigint idx) @ [ ']' ])

    let unverifiedTagChars: char list = UnverifiedTag |> Seq.toList

    let rec takeAsciiDigitsAcc (cs: char list) (accChars: char list) (accVal: bigint) : ParsedDigits =
        match cs with
        | [] -> {
            Chars = List.rev accChars
            Val = accVal
            Rest = []
          }
        | c :: rest ->
            match asciiDigitVal c with
            | Some d -> takeAsciiDigitsAcc rest (c :: accChars) (accVal * 10I + bigint d)
            | None -> {
                Chars = List.rev accChars
                Val = accVal
                Rest = cs
              }

    let atWordBoundary (rem: char list) : bool =
        match rem with
        | [] -> true
        | c :: _ -> not (isAsciiWord c)

    let isSourceWord (c1: char) (c2: char) (c3: char) (c4: char) (c5: char) (c6: char) : bool =
        (c1 = 'S' || c1 = 's')
        && (c2 = 'O' || c2 = 'o')
        && (c3 = 'U' || c3 = 'u')
        && (c4 = 'R' || c4 = 'r')
        && (c5 = 'C' || c5 = 'c')
        && (c6 = 'E' || c6 = 'e')

    let rec takeWsChars (cs: char list) (acc: char list) : WsSplit =
        match cs with
        | [] -> { Ws = List.rev acc; Rest = [] }
        | c :: rest ->
            if isWs c then
                takeWsChars rest (c :: acc)
            else
                { Ws = List.rev acc; Rest = cs }

    let tryMatchCitationToken (prevIsWord: bool) (cs: char list) : MatchedToken option =
        match cs with
        | [] -> None
        | '[' :: c1 :: rest1 ->
            match superscriptToDigit c1 with
            | Some d ->
                match rest1 with
                | ']' :: rem ->
                    Some {
                        Raw = [ '['; c1; ']' ]
                        Digit = bigint d
                        AlreadyCanonical = true
                        Rest = rem
                    }
                | _ -> None
            | None ->
                match asciiDigitVal c1 with
                | Some d0 ->
                    let pd = takeAsciiDigitsAcc rest1 [ c1 ] (bigint d0)

                    match pd.Rest with
                    | ']' :: rem ->
                        let raw = '[' :: (pd.Chars @ [ ']' ])
                        let isCanon = pd.Val >= 10I && c1 <> '0' && pd.Chars = posToDigits pd.Val

                        Some {
                            Raw = raw
                            Digit = pd.Val
                            AlreadyCanonical = isCanon
                            Rest = rem
                        }
                    | _ -> None
                | None -> None
        | '(' :: c1 :: rest1 ->
            match superscriptToDigit c1 with
            | Some d ->
                match rest1 with
                | ')' :: rem ->
                    Some {
                        Raw = [ '('; c1; ')' ]
                        Digit = bigint d
                        AlreadyCanonical = false
                        Rest = rem
                    }
                | _ -> None
            | None ->
                match asciiDigitVal c1 with
                | Some d0 ->
                    let pd = takeAsciiDigitsAcc rest1 [ c1 ] (bigint d0)

                    match pd.Rest with
                    | ')' :: rem ->
                        Some {
                            Raw = '(' :: (pd.Chars @ [ ')' ])
                            Digit = pd.Val
                            AlreadyCanonical = false
                            Rest = rem
                        }
                    | _ -> None
                | None -> None
        | '^' :: c1 :: rest1 ->
            match superscriptToDigit c1 with
            | Some d ->
                if atWordBoundary rest1 then
                    Some {
                        Raw = [ '^'; c1 ]
                        Digit = bigint d
                        AlreadyCanonical = false
                        Rest = rest1
                    }
                else
                    None
            | None ->
                match asciiDigitVal c1 with
                | Some d0 ->
                    let pd = takeAsciiDigitsAcc rest1 [ c1 ] (bigint d0)

                    if atWordBoundary pd.Rest then
                        Some {
                            Raw = '^' :: pd.Chars
                            Digit = pd.Val
                            AlreadyCanonical = false
                            Rest = pd.Rest
                        }
                    else
                        None
                | None -> None
        | c1 :: c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: restAfterW0 ->
            if not prevIsWord && isSourceWord c1 c2 c3 c4 c5 c6 && isWs w0 then
                let wsRun = takeWsChars restAfterW0 [ w0 ]
                let prefix = [ c1; c2; c3; c4; c5; c6 ]

                match wsRun.Rest with
                | n0 :: restN ->
                    match superscriptToDigit n0 with
                    | Some d ->
                        if atWordBoundary restN then
                            Some {
                                Raw = prefix @ wsRun.Ws @ [ n0 ]
                                Digit = bigint d
                                AlreadyCanonical = false
                                Rest = restN
                            }
                        else
                            None
                    | None ->
                        match asciiDigitVal n0 with
                        | Some d0 ->
                            let pd = takeAsciiDigitsAcc restN [ n0 ] (bigint d0)

                            if atWordBoundary pd.Rest then
                                Some {
                                    Raw = prefix @ wsRun.Ws @ pd.Chars
                                    Digit = pd.Val
                                    AlreadyCanonical = false
                                    Rest = pd.Rest
                                }
                            else
                                None
                        | None -> None
                | [] -> None
            else
                match superscriptToDigit c1 with
                | Some d ->
                    Some {
                        Raw = [ c1 ]
                        Digit = bigint d
                        AlreadyCanonical = false
                        Rest = c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: restAfterW0
                    }
                | None -> None
        | c1 :: rest ->
            match superscriptToDigit c1 with
            | Some d ->
                Some {
                    Raw = [ c1 ]
                    Digit = bigint d
                    AlreadyCanonical = false
                    Rest = rest
                }
            | None -> None

    let charsToString (cs: char list) : string = String(List.toArray cs)

    let disposeToken
        (sourceCount: int)
        (strictMode: bool)
        (raw: char list)
        (digit: bigint)
        (alreadyCanonical: bool)
        : TokenDisposition =
        if digit >= 1I && digit <= bigint sourceCount then
            let idx = int digit
            let canon = canonicalMarkerChars idx

            if alreadyCanonical then
                {
                    Replacement = canon
                    Event = None
                    Stripped = false
                }
            else
                {
                    Replacement = canon
                    Event =
                        Some {
                            Variant = charsToString raw
                            Digit = digit
                            Action = NormalisedToCanonical idx
                        }
                    Stripped = false
                }
        elif strictMode then
            {
                Replacement = unverifiedTagChars
                Event =
                    Some {
                        Variant = charsToString raw
                        Digit = digit
                        Action = UnverifiedTagged
                    }
                Stripped = false
            }
        else
            {
                Replacement = []
                Event =
                    Some {
                        Variant = charsToString raw
                        Digit = digit
                        Action = StrippedPhantom
                    }
                Stripped = true
            }

    let scanCitationsOnce (sourceCount: int) (strictMode: bool) (prevIsWord: bool) (cs: char list) : ScanPassOut =
        let rec loop
            (prevWord: bool)
            (rem: char list)
            (accRevChars: char list)
            (accRevEvents: KernelEvent list)
            (accStripped: bool)
            =
            match rem with
            | [] -> {
                Chars = List.rev accRevChars
                Events = List.rev accRevEvents
                Stripped = accStripped
              }
            | c :: rest ->
                match tryMatchCitationToken prevWord rem with
                | Some tok ->
                    let disp =
                        disposeToken sourceCount strictMode tok.Raw tok.Digit tok.AlreadyCanonical

                    let nextPrevWord =
                        match List.rev tok.Raw with
                        | lastC :: _ -> isAsciiWord lastC
                        | [] -> false

                    let nextRevChars =
                        (accRevChars, disp.Replacement) ||> List.fold (fun acc ch -> ch :: acc)

                    let nextRevEvents =
                        match disp.Event with
                        | None -> accRevEvents
                        | Some e -> e :: accRevEvents

                    loop nextPrevWord tok.Rest nextRevChars nextRevEvents (accStripped || disp.Stripped)
                | None -> loop (isAsciiWord c) rest (c :: accRevChars) accRevEvents accStripped

        loop prevIsWord cs [] [] false

    let rec scanCitationsFixpoint
        (sourceCount: int)
        (strictMode: bool)
        (fuel: int)
        (cs: char list)
        (accEvents: KernelEvent list)
        : char list * KernelEvent list =
        let pass = scanCitationsOnce sourceCount strictMode false cs
        let evts = accEvents @ pass.Events

        if not pass.Stripped || fuel <= 0 then
            pass.Chars, evts
        else
            scanCitationsFixpoint sourceCount strictMode (fuel - 1) pass.Chars evts

    let normaliseCitations (sourceCount: int) (policy: RagCitationPolicy) (text: string) : KernelResult =
        let safeCount = max 0 sourceCount

        if policy = Off then
            {
                Text = text
                Events = []
                Normalisations = 0
                Strips = 0
                UnverifiedTags = 0
            }
        elif isNull text then
            {
                Text = ""
                Events = []
                Normalisations = 0
                Strips = 0
                UnverifiedTags = 0
            }
        else
            let strictMode = (policy = Strict)
            let cs = text |> Seq.toList

            let outChars, evts =
                scanCitationsFixpoint safeCount strictMode (countNumericChars cs + 1) cs []

            let normalisations =
                evts
                |> List.sumBy (fun e ->
                    match e.Action with
                    | NormalisedToCanonical _ -> 1
                    | _ -> 0)

            let unverified =
                evts
                |> List.sumBy (fun e ->
                    match e.Action with
                    | UnverifiedTagged -> 1
                    | _ -> 0)

            let strips =
                evts
                |> List.sumBy (fun e ->
                    match e.Action with
                    | StrippedPhantom
                    | UnverifiedTagged -> 1
                    | NormalisedToCanonical _ -> 0)

            {
                Text = charsToString outChars
                Events = evts
                Normalisations = normalisations
                Strips = strips
                UnverifiedTags = unverified
            }

    let clampEventDigit (d: bigint) : int =
        if d > bigint Int32.MaxValue then Int32.MaxValue
        elif d < 0I then 0
        else int d

    let toPublicResult (kr: KernelResult) : NormaliseResult = {
        Text = kr.Text
        Events =
            kr.Events
            |> List.map (fun e -> {
                Variant = e.Variant
                Digit = clampEventDigit e.Digit
                Action = e.Action
            })
        Normalisations = kr.Normalisations
        Strips = kr.Strips
        UnverifiedTags = kr.UnverifiedTags
    }

/// Normalise citations in `text` against the retrieved source list
/// per `policy`. Returns the rewritten text plus the per-event
/// detail and aggregate counters derived from it. `Off` policy
/// short-circuits to identity.
let normalise (sources: RetrievedSource list) (policy: RagCitationPolicy) (text: string) : NormaliseResult =
    if policy = Off then
        NormaliseResult.identity text
    else
        CitationNormaliserKernel.normaliseCitations sources.Length policy text
        |> CitationNormaliserKernel.toPublicResult