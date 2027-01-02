// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Globalization
open System.Text.RegularExpressions
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── The narrative grounding gate ────────────────────────
//
// A fact reference is OPTIONAL on a `Metric` span. That is
// right for an authored narrative and wrong for a model-written one: a
// model can state a figure that is plausible, well formatted and wrong.
// The gate below is what a model-written narrative passes before it is
// published, and it refuses the document when ANY number in its content
// is not a reference that:
//
//   1. resolves — a Fact id the scope holds, or `<kind>:<id>` for a kind a
//      deployment registered (`ICitableReferenceKind`); an unregistered
//      kind is refused by name;
//   2. may be disclosed at the publishing surface (the one disclosure
//      predicate, through `IFactDisclosureGate`, so the deny is audited
//      like every other door's);
//   3. is current — the head of its lineage, not a superseded Fact;
//   4. states the value it refers to — compared by number at the
//      precision the narrative states it, so "1.25m" for 1,248,300 passes
//      and "1.3m" does not.
//
// **What counts as a number.** A numeral anywhere in prose (any Unicode
// number character, so `½` and `²` count), or a number written in words
// (`twelve`, `million`, `doubled`). Both are refused outside a `Metric`
// span, and a span's LABEL is prose too — only its value may carry the
// figure. The word list is a policy value (`GroundingPolicy.NumberWords`)
// a deployment can extend for another language. Two whole numbers pass
// without a Fact (`NarrativeGrounding.checkWith`): one the wording in force
// asked for, and, at the repair loop's late stage only, a count of what
// the document itself lists.
//
// **What is checked.** The document's CONTENT: every element of every
// section, recursively (cards, accordions, tabs), tables and lists cell by
// cell, captions, alt text, code. The title, subtitle and section headings
// are STRUCTURE the deployment authors — the grounded run takes them from
// the registered shape, never from the model — and are not inspected. A
// `Component` block's props are prose, except a `factRefs` prop: a
// comma-separated list of references a chart component draws its values
// from, which are checked as citations (resolve, disclosable, current) with
// no stated value to compare.
//
// **Keys are not figures.** A label in a KEY POSITION — a table's column
// header, the first cell of a table row, a key/value grid's key, a tick of a
// chart component's `axis` prop — names what the figures beside it are
// about. It is a key, and passes without a reference, when it is a period in
// the deployment's grammar (`isPeriodLabel`: a calendar day, an ISO week, a
// month, a quarter, a year, or a period the policy declares: a composed
// gate's are `FactsComposeOptions.PeriodLabels`), or when it
// names the subject of every reference its row, column or entry cites: a
// Fact's, a published model output's or a view point's, as this gate re-read
// it, so a name that holds a number is known by what the row cites and never by
// how it looks. Anything else in a key position — a free number, a currency
// figure, a label naming a subject the cited references are not about — is read
// as prose, as everywhere else. A key is not an admission: it is recorded
// nowhere and the certificate seals nothing for it.
//
// **Derived figures.** A figure computed from two Facts — "margin was
// 12.5%" from revenue and cost — is refused when the model writes it: it is
// not a reference to anything, and stated as a span citing one of its
// inputs it misstates that input. It is admitted only as an AUTHORISED
// CALCULATION: a `calc:` reference the server computed by a formula the
// deployment declared (`NarrativeCalculations`), which this gate resolves
// itself by deriving the figure again from the cited Facts as they are now,
// through the declaration's own evaluation, and checking the reference's
// content address. A reader traces it to its Facts and its formula through
// the certificate, which seals each calculation it admits. A deployment
// that declares none can still assert a derived figure as a Fact first (a
// `Computed` method naming its inputs).
//
// **Forecasts.** A forecast is admitted only as a DECLARED FORECAST: a
// `fcst:` reference the server fitted by a method the deployment declared
// (`NarrativeForecasts`), which this gate fits again from the cited series as
// it is now. It must be stated whole — its label word, its period, its value
// and its backtest error — so it never reads as an actual
// (`IncompleteForecast`), and at a surface that publishes beyond the
// conversation it must carry an interval. A model-backed forecast from a line
// its monitoring has suspended (`ModelLineMonitoring`) is withheld at such a
// surface, the suspension named with its reason and date as the policy; in
// the conversation it holds only as stated with the warning beside it.
//
// **Published model outputs.** A model's published output is a `ModelledFact`,
// never a Fact, and is cited only as an `mfact:` reference
// (`ModelledFactCitation`): re-read from the modelled fact store in the
// caller's scope, checked to be its own record, judged at the surface and
// compared at its stated precision. The kind exists when a modelled fact store
// is composed. A modelled fact id cited bare, or a Fact id cited as `mfact:`,
// resolves to nothing, and the certificate seals each modelled fact it admits
// with its model's provenance, beside the Facts.

/// What one reference resolved to, as the pure check reads it.
type GroundingResolution =
    /// Current and disclosable. `Renderings` are the forms it may be stated
    /// as; `Value` its number when it has one; `PercentAsFraction` says a
    /// stated `%` reads the value as a fraction (0.125 ⇒ 12.5%).
    | GroundingCurrent of renderings: string list * value: decimal option * percentAsFraction: bool
    | GroundingUnresolved
    | GroundingSuperseded of supersededBy: string option
    | GroundingWithheld of policyRef: string
    | GroundingUnregisteredKind of kind: string
    /// A declared forecast that holds: the points a span may state, and what
    /// each must be stated with.
    | GroundingForecast of statement: ForecastStatement
    /// A published model output (`mfact:`) whose run mode is not admitted on
    /// this surface (`extendedPreview` or `refitPreview` when only approved
    /// outputs are admitted).
    | GroundingUnapprovedRunMode of runMode: string

/// The tunable half of the gate. Deliberately small: what a number IS may
/// vary by language; what a grounded number must be does not.
type GroundingPolicy = {
    /// Lower-case words that state a quantity. A word in prose matching one
    /// is an unreferenced number.
    NumberWords: Set<string>
    /// The deployment's own period labels (a fiscal period, `FY26 P05`), each
    /// a pattern that must match the whole of a label in a key position. The
    /// calendar forms are periods whatever this holds
    /// (`NarrativeGrounding.isPeriodLabel`); `NarrativeGrounding.withPeriodLabels`
    /// (checked, typed forms; what `FactsComposeOptions.PeriodLabels` composes)
    /// and `NarrativeGrounding.withPeriodPatterns` (unchecked expressions)
    /// declare more, ignoring case. Empty by default.
    PeriodPatterns: Regex list
}

/// How a declared period or week number is written.
type PeriodNumberText =
    /// Without a leading zero: `P3`, `W9`.
    | Unpadded
    /// Two digits, with a leading zero below ten: `P03`, `W09`.
    | ZeroPadded
    /// Either way: `P3` and `P03`.
    | PaddedOrNot

/// One part of a declared period label, in the order it is written.
type PeriodLabelPart =
    /// Written as it stands, ignoring case and repeated spaces: a marker
    /// (`FY`, ` P`, ` / W`). Letters, spaces, `/` and `-` only, and no number
    /// word. Adjacent text parts are read as one text, joined.
    | LabelText of text: string
    /// A year from `first` to `last` (both written in full, from 1900 to
    /// 2199), written with `digits` digits: 4 (`2025`) or its last 2 (`25`).
    | LabelYear of digits: int * first: int * last: int
    /// A period of the year from 1 to `last` (at most 13): a fiscal period,
    /// a month, or a quarter (`last` 4).
    | LabelPeriod of last: int * written: PeriodNumberText
    /// A week of the year from 1 to `last` (at most 53).
    | LabelWeek of last: int * written: PeriodNumberText

/// A period label a host declares to the grounding gate: its parts in the
/// order they are written (`FY` + a year + ` P` + a period reads `FY26 P05`).
/// Typed rather than a regular expression so it cannot be written wider than
/// a period: every number is bounded, written in ASCII digits, introduced by a
/// marker carrying a letter and never run into a letter after it, and its text
/// carries no symbol and no number word, so no label it admits is a bare
/// number. Declaring refuses (`PeriodLabelForm.malformed`, reading adjacent
/// text joined) a number whose marker ends in an ISO 4217 currency code or a
/// currency noun (`GBP `, ` pounds `), and a number followed by text that
/// opens with a currency code or noun, a percentage word (`percent`, `pct`,
/// `per cent`) or a magnitude suffix (`k`, `m`, `mn`, `bn`, ...), except a
/// word that runs straight into the next number as its marker (` M` in
/// `FY2026 M3`). Those lists are fixed, in English.
type PeriodLabelForm = {
    /// The parts, in the order they are written.
    Parts: PeriodLabelPart list
}

/// Construction, description and validation of `PeriodLabelForm`.
[<RequireQualifiedAccess>]
module PeriodLabelForm =

    /// The form written as `parts`.
    let create (parts: PeriodLabelPart list) : PeriodLabelForm = { Parts = parts }

    let private writtenAs (written: PeriodNumberText) : string =
        match written with
        | Unpadded -> ""
        | ZeroPadded -> ", two digits"
        | PaddedOrNot -> ", one or two digits"

    let private describePart (part: PeriodLabelPart) : string =
        match part with
        | LabelText text -> text
        | LabelYear(digits, first, last) -> sprintf "{year %d-%d, %d digits}" first last digits
        | LabelPeriod(last, written) -> sprintf "{period 1-%d%s}" last (writtenAs written)
        | LabelWeek(last, written) -> sprintf "{week 1-%d%s}" last (writtenAs written)

    /// The form as a refusal names it: `FY{year 2020-2035, 2 digits} P{period 1-13, two digits}`.
    let describe (form: PeriodLabelForm) : string =
        form.Parts |> List.map describePart |> String.concat ""

    let private isSeparator (c: char) = c = ' ' || c = '/' || c = '-'

    let private words = Regex(@"\p{L}+", RegexOptions.CultureInvariant)

    /// The ISO 4217 currency codes. A label word that is one, in any case,
    /// beside a number reads that number as money ("GBP 2026"), since a
    /// declared label is matched ignoring case.
    let private currencyCodes: Set<string> =
        set (
            ("AED AFN ALL AMD ANG AOA ARS AUD AWG AZN BAM BBD BDT BGN BHD BIF BMD BND BOB BOV BRL BSD BTN BWP "
             + "BYN BZD CAD CDF CHE CHF CHW CLF CLP CNY COP COU CRC CUC CUP CVE CZK DJF DKK DOP DZD EGP ERN ETB "
             + "EUR FJD FKP GBP GEL GHS GIP GMD GNF GTQ GYD HKD HNL HRK HTG HUF IDR ILS INR IQD IRR ISK JMD JOD "
             + "JPY KES KGS KHR KMF KPW KRW KWD KYD KZT LAK LBP LKR LRD LSL LYD MAD MDL MGA MKD MMK MNT MOP MRU "
             + "MUR MVR MWK MXN MXV MYR MZN NAD NGN NIO NOK NPR NZD OMR PAB PEN PGK PHP PKR PLN PYG QAR RON RSD "
             + "RUB RWF SAR SBD SCR SDG SEK SGD SHP SLE SLL SOS SRD SSP STN SVC SYP SZL THB TJS TMT TND TOP TRY "
             + "TTD TWD TZS UAH UGX USD USN UYI UYU UYW UZS VED VES VND VUV WST XAF XAG XAU XBA XBB XBC XBD XCD "
             + "XCG XDR XOF XPD XPF XPT XSU XTS XUA XXX YER ZAR ZMW ZWG ZWL")
                .Split(' ')
        )

    /// Words after a number that read it as a percentage or a magnitude:
    /// "3 pct", "2026 bn", "40 k". "per cent" is read as two words.
    let private unitWords: Set<string> =
        set [
            "percent"
            "percentage"
            "pct"
            "bp"
            "bps"
            "k"
            "m"
            "mm"
            "mn"
            "mln"
            "b"
            "bn"
            "bln"
            "tn"
            "trn"
        ]

    /// `parts` with each run of adjacent text parts read as one text, joined,
    /// each with the indices of the first and last part it stands for.
    let private joined (parts: PeriodLabelPart list) : (int * int * PeriodLabelPart) list =
        parts
        |> List.indexed
        |> List.fold
            (fun acc (i, part) ->
                match part, acc with
                | LabelText next, (first, _, LabelText text) :: rest -> (first, i, LabelText(text + next)) :: rest
                | LabelText null, _ -> (i, i, LabelText "") :: acc
                | _ -> (i, i, part) :: acc)
            []
        |> List.rev

    /// What is wrong with `form`, in the order its parts are written, reading
    /// `numberWords` as the words that state a quantity; empty when it may be
    /// declared. Adjacent text parts are judged joined, as they are written.
    let malformed (numberWords: Set<string>) (form: PeriodLabelForm) : string list =
        let parts = form.Parts
        let segments = joined parts

        let at i (part: PeriodLabelPart) =
            sprintf "part %d (%s)" (i + 1) (describePart part)

        let segmentAt (first, last, part) =
            if first = last then
                at first part
            else
                sprintf "parts %d-%d (%s)" (first + 1) (last + 1) (describePart part)

        let textAt k =
            match List.tryItem k segments with
            | Some(_, _, LabelText text) -> Some text
            | _ -> None

        let wordsOf (text: string) =
            words.Matches text |> Seq.map _.Value |> List.ofSeq

        let isCurrencyCode (word: string) =
            currencyCodes.Contains(word.ToUpperInvariant())

        let numbered =
            parts
            |> List.exists (function
                | LabelText _ -> false
                | _ -> true)

        let problems = [
            if List.isEmpty parts then
                -1, "it has no parts"
            elif not numbered then
                -1, "it has no year, period or week"

            for i, part in List.indexed parts do
                match part with
                | LabelText text when String.IsNullOrWhiteSpace text -> i, sprintf "part %d is empty text" (i + 1)
                | LabelText text ->
                    match text |> Seq.tryFind (fun c -> not (Char.IsLetter c || isSeparator c)) with
                    | Some c -> i, sprintf "%s holds '%c': text holds letters, spaces, '/' and '-' only" (at i part) c
                    | None -> ()
                | _ -> ()

            for k, ((i, _, part) as segment) in List.indexed segments do
                match part with
                | LabelText text ->
                    match
                        wordsOf text
                        |> List.tryFind (fun w -> numberWords.Contains(w.ToLowerInvariant()))
                    with
                    | Some word ->
                        i, sprintf "%s states a quantity ('%s')" (segmentAt segment) (word.ToLowerInvariant())
                    | None -> ()
                | number ->
                    match textAt (k - 1) with
                    | Some text when text |> Seq.exists Char.IsLetter -> ()
                    | _ ->
                        i,
                        sprintf
                            "%s has no marker before it: a text part carrying a letter introduces every number, or the label could be a bare figure"
                            (at i part)

                    match List.tryItem (k + 1) segments with
                    | None -> ()
                    | Some(_, _, LabelText text) when text <> "" && isSeparator text[0] -> ()
                    | Some _ ->
                        i,
                        sprintf
                            "%s runs into what follows it: a number ends the label or is followed by a space, '/' or '-'"
                            (at i part)

                    match textAt (k - 1) |> Option.bind (wordsOf >> List.tryLast) with
                    | Some word when isCurrencyCode word ->
                        i, sprintf "%s reads as money: the word before it is a currency code ('%s')" (at i part) word
                    | Some word when GroundingGrammar.isCurrencyNoun word ->
                        i, sprintf "%s reads as money: the word before it is a currency noun ('%s')" (at i part) word
                    | _ -> ()

                    match textAt (k + 1) with
                    | Some text ->
                        match wordsOf text with
                        | word :: rest ->
                            // A word that runs straight into the next number is
                            // that number's marker ("FY2026 M3"), not a unit.
                            let marksNext =
                                List.isEmpty rest
                                && Char.IsLetter text[text.Length - 1]
                                && k + 2 < List.length segments

                            let lower = word.ToLowerInvariant()

                            let unit =
                                unitWords.Contains lower
                                || isCurrencyCode word
                                || GroundingGrammar.isCurrencyNoun word
                                || (lower = "per"
                                    && rest |> List.tryHead |> Option.map GroundingGrammar.singular = Some "cent")

                            if unit && not marksNext then
                                i,
                                sprintf
                                    "%s reads as money, a percentage or a magnitude: '%s' follows it"
                                    (at i part)
                                    word
                        | [] -> ()
                    | None -> ()

                    match number with
                    | LabelYear(digits, _, _) when digits <> 2 && digits <> 4 ->
                        i, sprintf "%s: a year is written with 2 or 4 digits" (at i part)
                    | LabelYear(_, first, last) when first > last ->
                        i, sprintf "%s: its first year is after its last" (at i part)
                    | LabelYear(_, first, last) when first < 1900 || last > 2199 ->
                        i, sprintf "%s: a year runs from 1900 to 2199" (at i part)
                    | LabelYear(2, first, last) when last - first >= 100 ->
                        i, sprintf "%s: a two-digit year spans at most 100 years" (at i part)
                    | LabelPeriod(last, _) when last < 1 || last > 13 ->
                        i, sprintf "%s: a period runs from 1 to at most 13" (at i part)
                    | LabelWeek(last, _) when last < 1 || last > 53 ->
                        i, sprintf "%s: a week runs from 1 to at most 53" (at i part)
                    | _ -> ()
        ]

        problems |> List.sortBy fst |> List.map snd

    /// The first problem with `form` (`malformed`), naming the form; `None`
    /// when it may be declared.
    let refusal (numberWords: Set<string>) (form: PeriodLabelForm) : string option =
        malformed numberWords form
        |> List.tryHead
        |> Option.map (fun problem -> sprintf "period label '%s': %s" (describe form) problem)

    let private numbers (written: PeriodNumberText) (last: int) : string list = [
        for n in 1..last do
            match written with
            | Unpadded -> string n
            | ZeroPadded -> n.ToString("D2", CultureInfo.InvariantCulture)
            | PaddedOrNot ->
                string n
                n.ToString("D2", CultureInfo.InvariantCulture)
    ]

    let private textOf (part: PeriodLabelPart) : string list =
        match part with
        | LabelText text -> [ Regex.Escape(Regex.Replace(text, " +", " ")) ]
        | LabelYear(digits, first, last) -> [
            for year in first..last ->
                if digits = 2 then
                    (year % 100).ToString("D2", CultureInfo.InvariantCulture)
                else
                    string year
          ]
        | LabelPeriod(last, written)
        | LabelWeek(last, written) -> numbers written last

    /// The whole-label pattern of a well-formed `form`: every number spelled
    /// out as the values its bounds allow, so a Unicode digit, a value out of
    /// bounds or a longer digit run never matches, and matched without
    /// backtracking, so a long label costs linear time.
    let internal pattern (form: PeriodLabelForm) : Regex =
        let alternatives (choices: string list) =
            match choices with
            | [ single ] -> single
            | many ->
                many
                |> List.distinct
                |> List.sortByDescending String.length
                |> String.concat "|"
                |> sprintf "(?:%s)"

        let body =
            joined form.Parts
            |> List.map (fun (_, _, part) -> alternatives (textOf part))
            |> String.concat ""

        Regex(
            sprintf @"\A(?:%s)\z" body,
            RegexOptions.CultureInvariant
            ||| RegexOptions.IgnoreCase
            ||| RegexOptions.NonBacktracking
        )

// ─── A figure read through a declared view ───────────────────────────
//
// A view-sourced series point carries no fact id: its provenance is the
// series' view identity. A narrative cites one as a `view:` reference naming
// the view, its version, the drawn column, its arguments, the read (the
// subject prefix and period range a page reads) and the point (its subject
// and period). The gate admits it by DERIVATION, as it fits a forecast again:
// it reads the view again for the narrative's reader at the narrative's
// surface and compares the point. The facts behind the point are derived in
// the same re-read, so the certificate traces the figure to published facts.
// A bucket of a series read at a coarser period grain is cited by a
// reference that also names the grain and the periods of the table's own
// grain the bucket summed (`ViewRegistry.bucketCitation` mints it). The gate
// reads those periods again and the bucket again, and refuses a reference
// whose periods are not the bucket's, naming each period that differs.
// The fact tier's view registry implements the kind
// (`ViewRegistry.citations`); it rides the citable-reference seam, so the
// gate needs no view type and finds it among the kinds it is given.

/// Why a `view:` reference does not resolve. Each case names what to repair.
[<RequireQualifiedAccess>]
type ViewCitationRefusal =
    /// The reference is not the `view:` grammar.
    | MalformedReference of reference: string
    /// No view of this id is registered.
    | UndeclaredView of view: string * declared: string list
    /// The view does not take the arguments the reference names: an unknown
    /// parameter, a required one missing, or a value of the wrong type.
    | ArgumentsNotTaken of view: string * reason: string
    /// The read the reference names was refused: a column the view does not
    /// answer, a view that cannot be drawn as a series, a slice or an
    /// evaluation refused, or a bucket whose summed periods are not the ones
    /// the reference names.
    | ReadRefused of view: string * reason: string
    /// The view's result has no point at the subject and period cited.
    | NoSuchPoint of view: string * subject: string * period: string
    /// The point is there and holds no number.
    | PointWithoutValue of view: string * subject: string * period: string

/// What a `view:` reference re-reads to, when it holds.
type ViewCitationRecord = {
    /// The reference as cited.
    Reference: string
    /// The view's id, version, pipeline hash and model hash, as the re-read
    /// evaluated it.
    View: FactSeriesViewIdentity
    /// The drawn column.
    Column: string
    /// The arguments, `name=value` as the reference writes them, by name.
    Arguments: string list
    /// The read's subject prefix (member ids), as a page reads the view.
    ReadPrefix: string list
    /// The read's period start, inclusive.
    ReadFrom: DateTime
    /// The read's period end, exclusive.
    ReadTo: DateTime
    /// The point's subject (member ids from the hierarchy root).
    Subject: string list
    /// The point's period start, inclusive.
    PeriodFrom: DateTime
    /// The point's period end, exclusive.
    PeriodTo: DateTime
    /// The point's number.
    Value: decimal
    /// The point's number rendered in the column's display format, as the
    /// page draws it.
    Rendering: string
    /// Whether a stated `%` reads the value as a fraction.
    PercentAsFraction: bool
    /// The published facts the point was computed from, in slice order. A
    /// point over a single fact names exactly that fact.
    Inputs: string list
    /// How many there were; more than `Inputs` holds when the list was capped.
    InputCount: int
    /// `true` when `Inputs` are the point's own facts; `false` when the view
    /// combines rows (a join, a ranking, a grouping that is not the point's
    /// own subject and period), so they are every fact the read's lineage read.
    PointLocal: bool
}

/// What re-reading a `view:` reference answers.
type ViewCitationCheck =
    /// The point holds, with the figure and the facts behind it.
    | ViewCitationHolds of ViewCitationRecord
    /// The view has moved to another version since the reference was minted.
    | ViewCitationMoved of version: string
    /// The point exists, and the reader may not see it at this surface.
    | ViewCitationWithheld of policyRef: string
    /// The reference does not resolve, and why.
    | ViewCitationRefused of ViewCitationRefusal

/// A citable reference kind that re-reads a declared view for the narrative's
/// reader at the narrative's surface. The grounding gate takes the kind named
/// `ViewCitation.ReferenceKind` through this face when it offers it; the
/// plain `Resolve` (a scope id and no surface) answers `Unresolved`, since a
/// view is only ever read under a resolved scope's gate.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type IViewCitationKind =
    inherit ICitableReferenceKind

    /// Re-read the view a reference id (the part after the `:`) names, for
    /// `principal` in `scope`, every slice judged at `surface`.
    abstract Recheck:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * referenceId: string ->
            Async<ViewCitationCheck>

/// A view kind that reads what one pass of the gate cites together. A kind
/// that does not offer it, a decorator over one included, is asked each
/// reference alone through `IViewCitationKind.Recheck`.
type internal IViewCitationPassKind =

    /// The re-read of each reference of one pass, for `principal` in `scope`
    /// at `surface`: `Recheck`'s answer, and its asks of the disclosure gate,
    /// for each reference as it is asked. `referenceIds` are the references the
    /// pass is about to ask. The function answered holds what the pass has
    /// read, so it is one pass's own: ask it a reference at a time, and let it
    /// go with the pass.
    abstract Pass:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * referenceIds: string list ->
            (string -> Async<ViewCitationCheck>)

/// The `view:` reference kind: its name, its certificate admission and the
/// wording of its refusals.
[<RequireQualifiedAccess>]
module ViewCitation =

    /// The reference kind of a figure read through a declared view, and the
    /// kind its certificate admission carries.
    [<Literal>]
    let ReferenceKind = NarrativeFacts.CitationRef.ViewKind

    /// The view's id, then its version.
    [<Literal>]
    let ViewAttribute = "view"

    /// The view's pipeline hash, then the hash of the model it was checked
    /// against.
    [<Literal>]
    let IdentityAttribute = "identity"

    /// The drawn column.
    [<Literal>]
    let ColumnAttribute = "column"

    /// The arguments, `name=value`, by name.
    [<Literal>]
    let ArgumentsAttribute = "arguments"

    /// The read: its subject prefix, its period start, its period end.
    [<Literal>]
    let ReadAttribute = "read"

    /// The point: its subject, its period start, its period end.
    [<Literal>]
    let PointAttribute = "point"

    /// How many facts are behind the point, and whether they are the point's
    /// own (`point`) or every fact the read's lineage read (`read`).
    [<Literal>]
    let InputCountAttribute = "inputCount"

    /// An instant as a reference and a certificate write it: the day alone at
    /// midnight, else the round-trip form.
    let instant (t: DateTime) : string =
        if t.TimeOfDay = TimeSpan.Zero then
            t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        else
            t.ToString("o", CultureInfo.InvariantCulture)

    /// One sentence naming what to repair.
    let describe (refusal: ViewCitationRefusal) : string =
        match refusal with
        | ViewCitationRefusal.MalformedReference reference ->
            sprintf
                "reference '%s' is not a view reference (view:<view>@<version>/<column>/<read subject>/<read from>/<read to>/<subject>/<from>/<to>[/@<grain>/<from>..<to>,…][/<name>=<value>]…)"
                reference
        | ViewCitationRefusal.UndeclaredView(view, declared) ->
            sprintf
                "no view '%s' is declared; the declared views are %s"
                view
                (match declared with
                 | [] -> "none"
                 | ds -> ds |> List.map (sprintf "'%s'") |> String.concat ", ")
        | ViewCitationRefusal.ArgumentsNotTaken(view, reason) ->
            sprintf "view '%s' does not take the arguments cited: %s" view reason
        | ViewCitationRefusal.ReadRefused(view, reason) -> sprintf "view '%s' could not be read: %s" view reason
        | ViewCitationRefusal.NoSuchPoint(view, subject, period) ->
            sprintf "view '%s' has no point for '%s' over %s" view subject period
        | ViewCitationRefusal.PointWithoutValue(view, subject, period) ->
            sprintf "view '%s' holds no number for '%s' over %s" view subject period

    /// The admission a cited view point is sealed as at `location`: the view,
    /// its identity, the column, the arguments, the read, the point, its
    /// rendering and the facts behind it, ordered by name as the signed body
    /// orders them.
    let admission (location: string) (record: ViewCitationRecord) : CertificateAdmission = {
        Kind = ReferenceKind
        Reference = record.Reference
        Location = location
        Attributes =
            [
                ViewAttribute, [ record.View.ViewId; record.View.Version ]
                IdentityAttribute, [ record.View.PipelineHash; record.View.ModelHash ]
                ColumnAttribute, [ record.Column ]
                ArgumentsAttribute, record.Arguments
                ReadAttribute,
                [
                    String.Join(">", record.ReadPrefix)
                    instant record.ReadFrom
                    instant record.ReadTo
                ]
                PointAttribute,
                [
                    String.Join(">", record.Subject)
                    instant record.PeriodFrom
                    instant record.PeriodTo
                ]
                CertificateAdmission.ResultAttribute, [ record.Rendering ]
                CertificateAdmission.InputsAttribute, record.Inputs
                InputCountAttribute, [ string record.InputCount; (if record.PointLocal then "point" else "read") ]
            ]
            |> List.sortBy fst
            |> List.map (fun (name, values) -> { Name = name; Values = values })
    }

module NarrativeGrounding =

    /// The reference kind of a Fact id.
    [<Literal>]
    let FactKind = NarrativeCitation.FactKind

    /// The `Component` prop carrying the references a chart draws from.
    [<Literal>]
    let FactRefsProp = NarrativeFacts.FactRefsProp

    /// English cardinals, scale words and multiplicatives
    /// (`GroundingGrammar.englishNumberWords`).
    let englishNumberWords: Set<string> = GroundingGrammar.englishNumberWords

    let defaultPolicy: GroundingPolicy = {
        NumberWords = englishNumberWords
        PeriodPatterns = []
    }

    /// The `Component` prop carrying a chart's axis: a comma-separated list
    /// of tick labels, each a key position.
    [<Literal>]
    let AxisProp = "axis"

    let private normalise (s: string) : string = GroundingGrammar.collapseSpaces s

    // ── Periods ─────────────────────────────────────────────────────

    /// Is `label`, the whole of it, a period in the calendar grammar
    /// (`GroundingGrammar.isPeriodLabel`: a calendar day, an ISO week, a month,
    /// a quarter, a year from 1900 to 2199) or one `policy` declares
    /// (`PeriodPatterns`)?
    let isPeriodLabel (policy: GroundingPolicy) (label: string) : bool =
        GroundingGrammar.isPeriodLabel policy.PeriodPatterns label

    /// `policy` with `patterns` declared as periods beside the calendar forms:
    /// regular expressions, each matched against the whole label, ignoring
    /// case (`@"FY\d{2} P(0[1-9]|1[0-3])"` for a thirteen-period year).
    /// Unchecked: an expression wider than a period (`.*`, `\d+`) admits
    /// figures in every key position. `withPeriodLabels` is the checked form.
    let withPeriodPatterns (patterns: string list) (policy: GroundingPolicy) : GroundingPolicy = {
        policy with
            PeriodPatterns = policy.PeriodPatterns @ List.map GroundingGrammar.periodPattern patterns
    }

    /// `policy` with `forms` declared as periods beside the calendar forms,
    /// each matched against the whole label, ignoring case. `Error` names the
    /// first form that is malformed (`PeriodLabelForm.refusal`) and declares
    /// nothing. The checked counterpart of `withPeriodPatterns`, and what
    /// `FactsComposeOptions.PeriodLabels` composes.
    let withPeriodLabels (forms: PeriodLabelForm list) (policy: GroundingPolicy) : Result<GroundingPolicy, string> =
        match forms |> List.tryPick (PeriodLabelForm.refusal policy.NumberWords) with
        | Some problem -> Error problem
        | None ->
            Ok {
                policy with
                    PeriodPatterns = policy.PeriodPatterns @ List.map PeriodLabelForm.pattern forms
            }

    /// Does `label` name `subject` (a readable subject, `hierarchy/member>member`):
    /// the whole subject, or a trailing run of its members, joined as the
    /// subject joins them or spaced (`member > member`) as a drawn table does?
    /// A label carrying no letter names no subject: in a rendering a member's
    /// own `/` reads as the joint before one, so `1/2` would be named by `2`.
    /// A gate that holds the members themselves reads `namesOf` instead.
    let private namesSubject (label: string) (subject: string) : bool =
        let names (l: string) =
            subject = l
            || subject.EndsWith(">" + l, StringComparison.Ordinal)
            || subject.EndsWith("/" + l, StringComparison.Ordinal)

        let l = normalise label

        l |> Seq.exists Char.IsLetter && (names l || names (l.Replace(" > ", ">")))

    /// Every label that names the subject at `path` (its members, root
    /// first), as `normalise` reads a label: each run of whole members ending
    /// with the last, joined `a>b` or, as a drawn table joins them, `a > b`;
    /// and, where `hierarchy` is known, the whole readable subject. Never a
    /// part of a member, so a member that holds a number is its name and a
    /// number inside one is not.
    let internal namesOf (hierarchy: string option) (path: string list) : Set<string> =
        let joined (members: string list) = [ String.concat ">" members; String.concat " > " members ]

        let runs =
            List.init (List.length path) (fun skipped -> List.skip skipped path)
            |> List.collect joined

        let whole =
            match hierarchy with
            | Some h when not (List.isEmpty path) -> joined path |> List.map (fun p -> h + "/" + p)
            | _ -> []

        runs @ whole |> List.map normalise |> Set.ofList

    let private wordPattern = Regex(@"\p{L}+", RegexOptions.CultureInvariant)

    /// Does `text` state a quantity — a numeral, or a number word?
    let statesNumber (policy: GroundingPolicy) (text: string) : bool =
        if String.IsNullOrEmpty text then
            false
        elif text |> Seq.exists Char.IsNumber then
            true
        else
            wordPattern.Matches(text)
            |> Seq.exists (fun m -> policy.NumberWords.Contains(m.Value.ToLowerInvariant()))

    // ── Numbers a reader never mistakes for a figure ────────────────

    /// One number stated in a run of text, as the two admissions read it.
    type NumberMention = GroundingGrammar.NumberMention

    /// `word` lower-cased and read in the singular (`GroundingGrammar.singular`).
    let singular (word: string) : string = GroundingGrammar.singular word

    /// Every number `text` states, in order: each numeral run and each number
    /// word `policy` names, which are exactly the numbers `statesNumber` sees.
    let mentions (policy: GroundingPolicy) (text: string) : NumberMention list =
        GroundingGrammar.mentions policy.NumberWords text

    /// Does the instruction state `mention`'s number counting the same thing
    /// (`GroundingGrammar.echoes`)?
    let echoes (instruction: NumberMention list) (mention: NumberMention) : bool =
        GroundingGrammar.echoes instruction mention

    /// The kind a reference names: `"fact"` for a bare Fact id, the prefix
    /// for `<kind>:<id>`. A Fact id is content-addressed hex and never
    /// carries a `:`.
    let referenceKind (reference: string) : string * string =
        match reference.IndexOf ':' with
        | i when i > 0 -> reference.Substring(0, i), reference.Substring(i + 1)
        | _ -> FactKind, reference

    // ── Claims ──────────────────────────────────────────────────────

    /// One thing in a document the gate must judge.
    type Claim =
        /// A prose run that may state a number.
        | ProseClaim of location: string * text: string
        /// A metric span: its label is prose, its value the stated figure.
        | MetricClaim of location: string * label: string * value: string * reference: string option
        /// A reference with no stated value (a chart component's `factRefs`).
        | CitationClaim of location: string * reference: string
        /// A label in a key position — a table's column header, a table row's
        /// first cell, a key/value grid's key, a chart's axis tick — and the
        /// references its column, row or entry cites (none for an axis tick).
        | KeyClaim of location: string * label: string * cited: string list

    let private spanClaims (at: string) (spans: InlineSpan list) : Claim list =
        let rec go (prefix: string) (spans: InlineSpan list) =
            spans
            |> List.mapi (fun j span ->
                let loc = sprintf "%s › span %d" prefix (j + 1)

                match span with
                | Text s
                | Emphasis s
                | Strong s
                | Code s -> [ ProseClaim(loc, s) ]
                | Metric(label, value, reference) -> [ MetricClaim(loc, label, value, reference) ]
                | Link(_, inner) -> go loc inner
                | Image(_, alt, title) ->
                    ProseClaim(loc, alt)
                    :: (title |> Option.map (fun t -> ProseClaim(loc, t)) |> Option.toList)
                | Br -> [])
            |> List.concat

        go at spans

    /// The references the `Metric` spans of `spans` cite.
    let private citedIn (spans: InlineSpan list) : string list =
        spanClaims "" spans
        |> List.choose (function
            | MetricClaim(_, _, _, Some reference) -> Some reference
            | _ -> None)

    /// The text of a cell that holds text alone (plain, emphasised or
    /// strong), or `None` when it holds anything else: a metric, a link, an
    /// image, code, or nothing.
    let private labelOf (cell: InlineSpan list) : string option =
        let parts =
            cell
            |> List.map (function
                | Text s
                | Emphasis s
                | Strong s -> Some s
                | _ -> None)

        if not (List.isEmpty parts) && List.forall Option.isSome parts then
            Some(parts |> List.choose id |> String.concat "")
        else
            None

    let private optProse (loc: string) (text: string option) : Claim list =
        text |> Option.map (fun t -> ProseClaim(loc, t)) |> Option.toList

    /// Where a claim sits: its section, the element that holds it (by that
    /// element's location) and the element that follows it there.
    type private ClaimContext = {
        Section: string
        At: string
        Next: NarrativeElement option
    }

    let rec private elementClaims
        (section: string)
        (at: string)
        (next: NarrativeElement option)
        (element: NarrativeElement)
        : (Claim * ClaimContext) list =
        let own (claims: Claim list) =
            let context = {
                Section = section
                At = at
                Next = next
            }

            claims |> List.map (fun c -> c, context)

        match element with
        | Paragraph spans -> own (spanClaims at spans)
        | Heading(_, spans) -> own (spanClaims at spans)
        | BulletList items
        | OrderedList items ->
            items
            |> List.mapi (fun k item -> spanClaims (sprintf "%s › item %d" at (k + 1)) item)
            |> List.concat
            |> own
        | KeyValueGrid pairs ->
            pairs
            |> List.mapi (fun k (key, spans) ->
                let loc = sprintf "%s › entry %d" at (k + 1)
                KeyClaim(loc, key, citedIn spans) :: spanClaims loc spans)
            |> List.concat
            |> own
        | Table(columns, rows) ->
            let headers =
                columns
                |> List.mapi (fun c (h, _) ->
                    let column =
                        rows
                        |> List.collect (fun row -> List.tryItem c row |> Option.map citedIn |> Option.defaultValue [])

                    KeyClaim(sprintf "%s › header %d" at (c + 1), h, List.distinct column))

            let cells =
                rows
                |> List.mapi (fun r row ->
                    let loc c =
                        sprintf "%s › row %d › column %d" at (r + 1) (c + 1)

                    row
                    |> List.mapi (fun c cell ->
                        match c, labelOf cell with
                        | 0, Some label -> [
                            KeyClaim(loc c, label, row |> List.tail |> List.collect citedIn |> List.distinct)
                          ]
                        | _ -> spanClaims (loc c) cell)
                    |> List.concat)
                |> List.concat

            own (headers @ cells)
        | Callout(_, spans) -> own (spanClaims at spans)
        | CodeBlock(_, content) -> own [ ProseClaim(at, content) ]
        | Blockquote(citation, spans) -> own (optProse at citation @ spanClaims at spans)
        | Divider -> []
        | Video spec ->
            own (
                optProse at spec.Caption
                @ (spec.Tracks |> List.map (fun t -> ProseClaim(at, t.Label)))
            )
        | Audio spec ->
            own (
                optProse at spec.Caption
                @ (spec.Tracks |> List.map (fun t -> ProseClaim(at, t.Label)))
            )
        | ImageGallery images ->
            images
            |> List.mapi (fun k img ->
                let loc = sprintf "%s › image %d" at (k + 1)
                ProseClaim(loc, img.Alt) :: optProse loc img.Caption)
            |> List.concat
            |> own
        | Embed spec -> own [ ProseClaim(at, spec.Title) ]
        | Card spec ->
            own (
                optProse at spec.Heading
                @ (spec.Image
                   |> Option.map (fun img -> ProseClaim(at, img.Alt) :: optProse at img.Caption)
                   |> Option.defaultValue [])
            )
            @ bodyClaims section at spec.Body
        | Accordion panels
        | Tabs panels ->
            panels
            |> List.mapi (fun k (label, body) ->
                let loc = sprintf "%s › panel %d" at (k + 1)
                own [ ProseClaim(loc, label) ] @ bodyClaims section loc body)
            |> List.concat
        | Component(name, props) ->
            let loc = sprintf "%s › component '%s'" at name

            props
            |> Map.toList
            |> List.collect (fun (key, value) ->
                if key = FactRefsProp then
                    NarrativeFacts.componentReferences value
                    |> List.map (fun r -> CitationClaim(loc, r))
                elif key = AxisProp then
                    value.Split([| ','; '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
                    |> List.ofArray
                    |> List.mapi (fun k tick -> KeyClaim(sprintf "%s › prop '%s' › tick %d" loc key (k + 1), tick, []))
                else
                    [ ProseClaim(sprintf "%s › prop '%s'" loc key, value) ])
            |> own

    and private bodyClaims
        (section: string)
        (at: string)
        (elements: NarrativeElement list)
        : (Claim * ClaimContext) list =
        elements
        |> List.mapi (fun i e ->
            elementClaims section (sprintf "%s › element %d" at (i + 1)) (List.tryItem (i + 1) elements) e)
        |> List.concat

    /// Every claim in the document's content with where it sits, in
    /// document order.
    let private locatedClaims (document: NarrativeDocument) : (Claim * ClaimContext) list =
        document.Sections
        |> List.collect (fun section -> bodyClaims section.Id (sprintf "section '%s'" section.Id) section.Elements)

    /// Every claim in the document's content, in document order.
    let claims (document: NarrativeDocument) : Claim list = locatedClaims document |> List.map fst

    /// The distinct references the document cites, first-seen order.
    let references (document: NarrativeDocument) : string list =
        claims document
        |> List.choose (function
            | MetricClaim(_, _, _, Some reference)
            | CitationClaim(_, reference) -> Some reference
            | _ -> None)
        |> List.distinct

    // ── Stated values ───────────────────────────────────────────────

    /// A stated figure read as a number: its value in base units, the
    /// half-unit of its last stated digit (also in base units), and whether
    /// it was stated as a percentage. `None` when the text is not a plain
    /// figure (it must then equal a rendering verbatim).
    let parseStated (stated: string) : (decimal * decimal * bool) option =
        let s = stated.Trim()

        if s = "" then
            None
        else
            let negative, rest =
                match s.[0] with
                | '-'
                | '−' -> true, s.Substring(1).TrimStart()
                | _ -> false, s
            // A leading currency symbol or code ("£", "$", "GBP ") — and
            // nothing else: a stated value that opens with words is not a
            // plain figure.
            let prefix =
                rest
                |> Seq.takeWhile (fun c -> not (Char.IsDigit c) && c <> '.')
                |> Seq.toArray
                |> String

            let prefixIsCurrency =
                let p = prefix.Trim()

                p = ""
                || (p |> Seq.forall (fun c -> not (Char.IsLetterOrDigit c)))
                || (p.Length = 3 && p |> Seq.forall Char.IsUpper)

            let body = rest.Substring(prefix.Length)

            let mantissa =
                body
                |> Seq.takeWhile (fun c -> Char.IsDigit c || c = ',' || c = '.')
                |> Seq.toArray
                |> String

            let suffix = body.Substring(mantissa.Length).Trim().ToLowerInvariant()
            let digits = mantissa.Replace(",", "")

            let scale, percent =
                match suffix with
                | "" -> Some 1m, false
                | "k" -> Some 1_000m, false
                | "m"
                | "mn" -> Some 1_000_000m, false
                | "b"
                | "bn" -> Some 1_000_000_000m, false
                | "%" -> Some 1m, true
                | _ -> None, false

            match scale, Decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
            | Some scale, (true, number) when digits <> "" && prefixIsCurrency ->
                let places =
                    match digits.IndexOf '.' with
                    | -1 -> 0
                    | i -> digits.Length - i - 1

                let halfUnit = 0.5m * scale / pown 10m places
                let value = (if negative then -number else number) * scale
                Some(value, halfUnit, percent)
            | _ -> None

    /// Does `stated` state the resolved value? A verbatim rendering always
    /// does; otherwise the stated figure, rounded at the precision it is
    /// stated to, must equal the value.
    let statesValue
        (stated: string)
        (renderings: string list)
        (value: decimal option)
        (percentAsFraction: bool)
        : bool =
        let n = normalise stated

        if renderings |> List.exists (fun r -> normalise r = n) then
            true
        else
            match value, parseStated stated with
            | Some v, Some(figure, halfUnit, percent) ->
                let target = if percent && percentAsFraction then v * 100m else v
                abs (figure - target) <= halfUnit
            | _ -> false

    /// The offences of a forecast stated as `stated` (`None`: cited without
    /// a stated value, as a chart cites). A point stated exactly as rendered
    /// passes, where an interval is required only when it carries one. A
    /// stated value that is no point's, or a backtest error or interval bound
    /// that is not the one fitted, is misstated; a point's value stated
    /// without its label word, its period, or its backtest error (its
    /// interval, where one is required) is incomplete, naming what is
    /// missing.
    let private judgeForecast
        (offence: GroundingOffenceReason -> GroundingOffence)
        (reference: string)
        (stated: string option)
        (statement: ForecastStatement)
        : GroundingOffence list =
        let accuracyPart =
            if statement.RequiresInterval then
                "interval"
            else
                "backtest error"

        let contains (text: string) (part: string) =
            (normalise text).IndexOf(normalise part, StringComparison.OrdinalIgnoreCase)
            >= 0

        // The point's value stated as a figure: the whole text a plain
        // figure at its precision, or the value's rendering as a token.
        let statesPoint (text: string) (point: ForecastPoint) =
            match parseStated text with
            | Some(figure, halfUnit, _) -> abs (figure - point.Stated) <= halfUnit
            | None ->
                Regex.IsMatch(
                    normalise text,
                    sprintf @"(?<![\d.,])%s(?![\d.,]*\d)" (Regex.Escape(normalise point.Value)),
                    RegexOptions.CultureInvariant
                )

        match stated with
        | None -> [ offence (IncompleteForecast(reference, [ "label"; "period"; accuracyPart ])) ]
        | Some text ->
            let verbatim =
                statement.Points
                |> List.exists (fun p -> normalise p.Rendering = normalise text)

            let carriesInterval =
                statement.Points
                |> List.exists (fun p -> normalise p.Rendering = normalise text && p.Interval.IsSome)

            if verbatim then
                if statement.RequiresInterval && not carriesInterval then
                    [ offence (IncompleteForecast(reference, [ "interval" ])) ]
                else
                    []
            else
                match statement.Points |> List.tryFind (statesPoint text) with
                | None ->
                    let current =
                        statement.Points
                        |> List.tryHead
                        |> Option.map _.Rendering
                        |> Option.defaultValue "no stated form"

                    [ offence (MisstatedValue(reference, text, current)) ]
                | Some point ->
                    let accuracyStated = contains text statement.Accuracy
                    let accuracyWritten = contains text "backtest"
                    // An interval the point has, written at all: its bounds
                    // are then judged with the rest of the statement.
                    let intervalWritten = point.Interval.IsSome && contains text "interval"

                    let missing = [
                        if not (contains text statement.Label) then
                            "label"
                        if not (contains text point.Period) then
                            "period"
                        if statement.RequiresInterval && not intervalWritten then
                            accuracyPart
                        elif not statement.RequiresInterval && not (accuracyStated || accuracyWritten) then
                            accuracyPart
                    ]

                    match missing with
                    | missing when not (List.isEmpty missing) -> [ offence (IncompleteForecast(reference, missing)) ]
                    | _ -> [ offence (MisstatedValue(reference, text, point.Rendering)) ]

    // ── The check ───────────────────────────────────────────────────

    /// The pure check under `options`: given how every reference resolved
    /// and the subject each current Fact reference is about (`subjectOf`;
    /// `None` for a reference with no subject), the verdict over `document`.
    /// Every offending claim is reported, in document order.
    ///
    /// A number in prose is refused unless EVERY number in that run is
    /// admitted, by one of two admissions, each recorded as a citation:
    ///
    ///  - **the instruction echo**, always applied: a whole number the
    ///    wording in force (the prompt, or the guidance of the section the
    ///    number sits in) states counting the same noun (`echoes`), cited
    ///    `instruction:<wording version>#<section id>`;
    ///  - **the structural count**, applied only at the repair loop's late
    ///    stage (`options.LateStage`): a whole number equal to the distinct
    ///    subjects the `Metric` spans of the same element cite, or to the
    ///    items or rows of the list or table that immediately follows that
    ///    element, cited `structural-count:<location>`.
    ///
    /// No other number becomes admissible: a percentage, a currency amount,
    /// a fraction or a decimal is never a whole number (`mentions`).
    ///
    /// A label in a key position (`KeyClaim`) is not a claim at all when it
    /// is a period (`isPeriodLabel`) or names the subject of every reference
    /// its row, column or entry cites (`named`: the label, then a reference);
    /// it is then neither refused nor admitted. Otherwise it is prose, judged
    /// as above.
    ///
    /// A figure in prose is never admitted by a calculation: a derived
    /// figure is stated as a `Metric` span citing a `calc:` reference, and
    /// judged like any other reference.
    ///
    /// Beside the verdict: each number admitted without a Fact (the two
    /// admissions above, and every cited `calc:` reference), as the location
    /// of the claim stating it and the citation admitting it, in document
    /// order (empty when the verdict is `Ungrounded`).
    let private judgeWith
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (subjectOf: string -> string option)
        (named: string -> string -> bool)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        : NarrativeGroundingVerdict * (string * NarrativeCitation) list =
        let offence loc claim reason = {
            Location = loc
            Claim = claim
            Reason = reason
        }

        let located = locatedClaims document

        let asked =
            match options.Instruction with
            | None -> fun (_: string) -> []
            | Some instruction ->
                let promptMentions = mentions policy instruction.Prompt

                let bySection =
                    instruction.Guidance |> Map.map (fun _ guidance -> mentions policy guidance)

                fun (section: string) -> promptMentions @ (bySection.TryFind section |> Option.defaultValue [])

        // The distinct subjects each element's Metric spans cite.
        let subjectsByElement =
            located
            |> List.choose (function
                | MetricClaim(_, _, _, Some reference), context ->
                    subjectOf reference |> Option.map (fun subject -> context.At, subject)
                | _ -> None)
            |> List.distinct
            |> List.countBy fst
            |> Map.ofList

        let counts (context: ClaimContext) : int list =
            let subjects = subjectsByElement.TryFind context.At |> Option.toList

            let following =
                match context.Next with
                | Some(BulletList items)
                | Some(OrderedList items) -> [ List.length items ]
                | Some(Table(_, rows)) -> [ List.length rows ]
                | _ -> []

            subjects @ following |> List.filter (fun n -> n > 0)

        // `Some admissions` when every number in `text` is admitted (none at
        // all when it states no number), each located at `loc`; `None` when
        // one is not.
        let admit (context: ClaimContext) (loc: string) (text: string) : (string * NarrativeCitation) list option =
            if not (statesNumber policy text) then
                Some []
            else
                match mentions policy text with
                | [] -> None
                | stated ->
                    let instruction = asked context.Section

                    let admitted =
                        stated
                        |> List.map (fun mention ->
                            match options.Instruction, mention.Whole with
                            | Some wording, _ when echoes instruction mention ->
                                Some(NarrativeCitation.instruction wording.Version context.Section)
                            | _, Some n when options.LateStage && List.contains n (counts context) ->
                                Some(NarrativeCitation.structuralCount loc)
                            | _ -> None)

                    if admitted |> List.forall Option.isSome then
                        Some(admitted |> List.choose (Option.map (fun citation -> loc, citation)))
                    else
                        None

        // A passage cited for context names a document, never a figure: a
        // number whose only citation is a `knowledge:` reference is refused
        // as such, whatever the reference resolves to, and so is a chart that
        // draws its values from one. Stating a current passage's own
        // rendering (its document's name) is citing it, not stating a figure.
        let groundsNoFigure (reference: string) (stated: string option) =
            fst (referenceKind reference) = NarrativeCitation.KnowledgeKind
            && match stated with
               | None -> true
               | Some s ->
                   statesNumber policy s
                   && match resolve reference with
                      | GroundingCurrent(renderings, value, asFraction) ->
                          not (statesValue s renderings value asFraction)
                      | _ -> true

        let undeclaredKind (reference: string) : (string * string) option =
            match options.Narrative with
            | None -> None
            | Some narrative ->
                let kind, _ = referenceKind reference

                if narrative.ReferenceKinds.Contains kind then
                    None
                else
                    Some(narrative.Key, kind)

        let judgeReference (loc: string) (claim: string) (reference: string) (stated: string option) =
            match undeclaredKind reference with
            | Some(narrativeKey, kind) -> [ offence loc claim (UndeclaredReferenceKind(narrativeKey, kind, reference)) ]
            | None ->
                match resolve reference with
                | _ when groundsNoFigure reference stated -> [ offence loc claim (KnowledgeGroundsNoFigure reference) ]
                | GroundingUnresolved -> [ offence loc claim (UnresolvedReference reference) ]
                | GroundingUnregisteredKind kind -> [ offence loc claim (UnregisteredReferenceKind(kind, reference)) ]
                | GroundingWithheld policyRef -> [ offence loc claim (UndisclosableReference(reference, policyRef)) ]
                | GroundingUnapprovedRunMode runMode -> [
                    offence loc claim (UnapprovedModelledRunMode(reference, runMode))
                  ]
                | GroundingSuperseded head -> [ offence loc claim (SupersededReference(reference, head)) ]
                | GroundingForecast statement -> judgeForecast (offence loc claim) reference stated statement
                | GroundingCurrent(renderings, value, asFraction) ->
                    match stated with
                    | Some s when not (statesValue s renderings value asFraction) ->
                        let current = renderings |> List.tryHead |> Option.defaultValue "no stated form"
                        [ offence loc claim (MisstatedValue(reference, s, current)) ]
                    | _ -> []

        // An authorised calculation, a declared forecast, a view figure or a
        // published model output the document cites is an admission too, and
        // so is a passage cited for context: the certificate seals each where
        // it is cited, beside the Facts.
        let calculation (loc: string) (reference: string) : (string * NarrativeCitation) list =
            match referenceKind reference with
            | kind, _ when
                kind = AuthorisedCalculation.ReferenceKind
                || kind = DeclaredForecast.ReferenceKind
                || kind = ViewCitation.ReferenceKind
                || kind = ModelledFactCitation.ReferenceKind
                || kind = NarrativeCitation.KnowledgeKind
                  ->
                  [
                      loc,
                      {
                          ReferenceKind = kind
                          Reference = reference
                      }
                  ]
            | _ -> []

        let prose (context: ClaimContext) (loc: string) (text: string) =
            match admit context loc text with
            | Some admissions -> [], admissions
            | None -> [ offence loc text UnreferencedNumber ], []

        let judged =
            located
            |> List.map (fun (claim, context) ->
                match claim with
                | ProseClaim(loc, text) -> prose context loc text
                | MetricClaim(loc, label, value, reference) ->
                    let claim = sprintf "%s = %s" label value
                    let labelOffence, admissions = prose context loc label

                    let valueOffence =
                        match reference with
                        | None -> [ offence loc claim MetricWithoutReference ]
                        | Some reference -> judgeReference loc claim reference (Some value)

                    let calculated =
                        match reference, valueOffence with
                        | Some reference, [] -> calculation loc reference
                        | _ -> []

                    labelOffence @ valueOffence, admissions @ calculated
                | CitationClaim(loc, reference) ->
                    match judgeReference loc reference reference None with
                    | [] -> [], calculation loc reference
                    | offences -> offences, []
                | KeyClaim(loc, label, cited) ->
                    // A key passes unrecorded: a period, or the subject of
                    // every reference its row, column or entry cites.
                    // Anything else is prose.
                    let namesCited = not (List.isEmpty cited) && cited |> List.forall (named label)

                    if isPeriodLabel policy label || namesCited then
                        [], []
                    else
                        prose context loc label)

        match judged |> List.collect fst with
        | [] ->
            let references =
                references document
                |> List.map (fun reference ->
                    let kind, _ = referenceKind reference

                    {
                        ReferenceKind = kind
                        Reference = reference
                    })

            let admitted = judged |> List.collect snd |> List.distinct

            (references @ (admitted |> List.map snd) |> List.distinct |> Grounded), admitted
        | offences -> Ungrounded offences, []

    /// What a certificate seals of a judged document: its admissions, in
    /// document order, or the offences that refuse it.
    let internal sealing
        (judged: NarrativeGroundingVerdict * (string * NarrativeCitation) list)
        : Result<CertificateAdmission list, GroundingOffence list> =
        match judged with
        | Ungrounded offences, _ -> Error offences
        | Grounded _, admitted ->
            Ok(
                admitted
                |> List.map (fun (location, citation) -> CertificateAdmission.ofCitation location citation)
            )

    /// `judgeWith` for a gate that re-read its references: `names` holds the
    /// labels that name the subject of each reference that has one
    /// (`namesOf`).
    let internal judgeNaming
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (subjectOf: string -> string option)
        (names: Map<string, Set<string>>)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        : NarrativeGroundingVerdict * (string * NarrativeCitation) list =
        let named (label: string) (reference: string) =
            names.TryFind reference |> Option.exists (Set.contains (normalise label))

        judgeWith policy resolve subjectOf named options document

    /// `judgeWith` for a caller that holds no more than each subject's
    /// rendering (`namesSubject`).
    let private judgeRendered
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (subjectOf: string -> string option)
        : GroundingCheckOptions -> NarrativeDocument -> NarrativeGroundingVerdict * (string * NarrativeCitation) list =
        judgeWith policy resolve subjectOf (fun label reference ->
            subjectOf reference |> Option.exists (namesSubject label))

    /// The pure check under `options`: given how every reference resolved
    /// and the subject each current Fact reference is about (`subjectOf`;
    /// `None` for a reference with no subject), the verdict over `document`.
    /// Every offending claim is reported, in document order. The admissions
    /// are `judgeWith`'s, described there.
    let checkWith
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (subjectOf: string -> string option)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        : NarrativeGroundingVerdict =
        judgeRendered policy resolve subjectOf options document |> fst

    /// What a certificate seals beside the Fact chain: every number
    /// `checkWith` admits in `document` without a Fact, with where it sits,
    /// in document order — one entry per citation and location. `Error`
    /// carries the offences when the document does not pass.
    let admissionsWith
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (subjectOf: string -> string option)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        : Result<CertificateAdmission list, GroundingOffence list> =
        judgeRendered policy resolve subjectOf options document |> sealing

    /// The pure check: given how every reference resolved, the verdict
    /// over `document`, with no instruction and not at the late stage: a
    /// number in prose is admitted only as a `Metric` span. Every offending
    /// claim is reported, in document order.
    let check
        (policy: GroundingPolicy)
        (resolve: string -> GroundingResolution)
        (document: NarrativeDocument)
        : NarrativeGroundingVerdict =
        checkWith policy resolve (fun _ -> None) GroundingCheckOptions.none document

    /// The Fact ids a verdict cites — what a certificate is issued over.
    let citedFactIds (citations: NarrativeCitation list) : string list = NarrativeCitation.factIds citations

    /// The fact tools: the ones the fact store declares on `ServerApp.AITools`
    /// (`FactsCompose.withOptions` reads this list), and the only ones a
    /// grounded run gives the model from the fact tier — the run adds the
    /// declared reference tools. The two reads, the two discovery surfaces
    /// (coverage by metric, the table listing by table), then the roll-up:
    /// a total over the population read, summed by the server so the model
    /// never adds figures itself.
    let factTools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list = [
        FactQueryTool.definition, FactQueryTool.execute
        PopulationQueryTool.definition, PopulationQueryTool.execute
        CoverageTool.definition, CoverageTool.execute
        FactTablesTool.definition, FactTablesTool.execute
        AggregateMetricTool.definition, AggregateMetricTool.execute
    ]

/// The fact tier's `INarrativeGroundingGate` (validator:NarrativeGroundingGate):
/// resolves every reference a document cites against the fact store, the
/// disclosure gate and the registered reference kinds, then applies the
/// pure check. Certifies through the composed grounding-certificate issuer.
type FactNarrativeGroundingGate
    (
        store: IFactStore,
        disclosure: IFactDisclosureGate,
        registry: Grounding.IMetricRegistry option,
        kinds: ICitableReferenceKind list,
        issuer: IGroundingCertificateIssuer,
        policy: GroundingPolicy,
        calculations: NarrativeCalculations,
        forecasts: NarrativeForecasts,
        models: BoundModelForecasts option
    ) =

    let kindsByName = kinds |> List.map (fun k -> k.Kind, k) |> Map.ofList

    /// The view kind, when the registered kind of that name re-reads views.
    let viewKind =
        match kindsByName.TryFind ViewCitation.ReferenceKind with
        | Some(:? IViewCitationKind as views) -> Some views
        | _ -> None

    /// Is `reference` a view figure this gate re-reads?
    let isView (reference: string) =
        viewKind.IsSome
        && fst (NarrativeGrounding.referenceKind reference) = ViewCitation.ReferenceKind

    /// The modelled fact kind, when a modelled fact store is composed.
    let modelledKind =
        match kindsByName.TryFind ModelledFactCitation.ReferenceKind with
        | Some(:? IModelledFactCitationKind as modelled) -> Some modelled
        | _ -> None

    /// Is `reference` a published model output this gate re-reads?
    let isModelledFact (reference: string) =
        modelledKind.IsSome
        && fst (NarrativeGrounding.referenceKind reference) = ModelledFactCitation.ReferenceKind

    /// Is `reference` an authorised calculation this gate derives itself?
    let isCalculation (reference: string) =
        not (NarrativeCalculations.isEmpty calculations)
        && fst (NarrativeGrounding.referenceKind reference) = AuthorisedCalculation.ReferenceKind

    /// The model lines the gate scores again, when any are allowed.
    let offered = models |> Option.filter (fun m -> not (List.isEmpty m.Allow))

    /// Is `reference` a forecast this gate fits or scores itself?
    let isForecast (reference: string) =
        (not (NarrativeForecasts.isEmpty forecasts) || offered.IsSome)
        && fst (NarrativeGrounding.referenceKind reference) = DeclaredForecast.ReferenceKind

    /// Is the forecast `reference` a model line's rather than a declared
    /// forecast's? Any name no declaration holds is read as a line, so a
    /// line taken off the allowlist is refused as such.
    let isModelForecast (reference: string) =
        offered.IsSome
        && match ForecastDeclaration.parseReference (snd (NarrativeGrounding.referenceKind reference)) with
           | Some(name, _, _, _, _, _, _, _) -> (NarrativeForecasts.tryFind name forecasts).IsNone
           | None -> false

    /// A value of `metric` as the check reads it, whether a Fact's or a
    /// published model output's: its rendering, its number, and whether a
    /// stated `%` reads it as a fraction.
    let figureOf (metric: MetricRef) (value: FactValue) : string * decimal option * bool =
        let metric = registry |> Option.bind (fun r -> r.TryGetMetric metric.Value)
        let rendering = FactRendering.renderFor metric value

        let value =
            match value with
            | Scalar d -> Some(DecimalText.toDecimal d)
            | _ -> None

        let asFraction =
            metric |> Option.exists (fun m -> m.DisplayFormat.Style = DisplayStyle.Percent)

        rendering, value, asFraction

    let currentOf (metric: MetricRef) (value: FactValue) : GroundingResolution =
        let rendering, value, asFraction = figureOf metric value
        GroundingCurrent([ rendering ], value, asFraction)

    /// Each Fact id's resolution, and the subject of each current one.
    let resolveFacts (scope: ResolvedScope) (principal: string) (surface: FactEgressSurface) (factIds: string list) = async {
        match factIds with
        | [] -> return Map.empty, Map.empty
        | ids ->
            let! verdicts = disclosure.Check(scope, principal, surface, ids)

            let! resolved =
                ids
                |> List.map (fun id -> async {
                    let! chain = store.QuerySupersessionChain(scope, id) |> FactStoreResult.orRaiseAsync

                    match List.tryFind (fun (f: Fact) -> f.FactId = id) chain with
                    | None -> return id, GroundingUnresolved, None
                    | Some fact ->
                        match verdicts.TryFind id with
                        | Some FactDisclosable ->
                            let head = List.last chain

                            if head.FactId <> id then
                                return id, GroundingSuperseded(Some head.FactId), None
                            else
                                return id, currentOf fact.Metric fact.Value, Some fact.Subject
                        | Some(FactNotDisclosable policyRef) -> return id, GroundingWithheld policyRef, None
                        | None -> return id, GroundingWithheld "unknown-fact", None
                })
                |> Async.Sequential

            let resolutions =
                resolved |> Array.map (fun (id, resolution, _) -> id, resolution) |> Map.ofArray

            let subjects =
                resolved
                |> Array.choose (fun (id, _, subject) -> subject |> Option.map (fun s -> id, s))
                |> Map.ofArray

            return resolutions, subjects
    }

    let resolveDeclared (scopeId: string) (principal: string) (reference: string) = async {
        let kind, id = NarrativeGrounding.referenceKind reference

        match kindsByName.TryFind kind with
        | None -> return reference, GroundingUnregisteredKind kind
        | Some k ->
            let! resolution = k.Resolve(scopeId, principal, id)

            return
                reference,
                match resolution with
                | CitableReferenceCurrent(renderings, value) -> GroundingCurrent(renderings, value, false)
                | CitableReferenceUnresolved -> GroundingUnresolved
                | CitableReferenceSuperseded by -> GroundingSuperseded by
                | CitableReferenceWithheld policyRef -> GroundingWithheld policyRef
    }

    /// A `calc:` reference, derived again from its inputs at `surface`, and
    /// its record when it holds.
    let resolveCalculation (scope: ResolvedScope) (principal: string) (surface: FactEgressSurface) (reference: string) = async {
        let _, id = NarrativeGrounding.referenceKind reference

        let! check = NarrativeCalculations.rederive calculations store disclosure registry scope principal surface id

        match check with
        | CalculationHolds record ->
            return reference, GroundingCurrent([ record.Rendering ], Some record.Stated, false), Some record
        | CalculationMoved successor -> return reference, GroundingSuperseded successor, None
        | CalculationWithheld policyRef -> return reference, GroundingWithheld policyRef, None
        | CalculationRefused _ -> return reference, GroundingUnresolved, None
    }

    /// A `fcst:` reference, fitted again from its series at `surface`, and
    /// its record when it holds.
    let resolveForecast (scope: ResolvedScope) (principal: string) (surface: FactEgressSurface) (reference: string) = async {
        let _, id = NarrativeGrounding.referenceKind reference

        let! check = NarrativeForecasts.rederive forecasts store disclosure registry scope principal surface id

        match check with
        | ForecastHolds record ->
            return reference, GroundingForecast(NarrativeForecasts.statement surface record), Some record
        | ForecastMoved successor -> return reference, GroundingSuperseded successor, None
        | ForecastWithheld policyRef -> return reference, GroundingWithheld policyRef, None
        | ForecastRefused _ -> return reference, GroundingUnresolved, None
    }

    /// A model-backed `fcst:` reference, scored again from its line and its
    /// inputs at `surface`, and its record when it holds. A suspended line's
    /// reference is withheld at a publishing surface and holds with its
    /// warning in the conversation (`ModelForecasts.rederive`).
    let resolveModelForecast
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (reference: string)
        =
        async {
            match offered with
            | None -> return reference, GroundingUnresolved, None
            | Some models ->
                let _, id = NarrativeGrounding.referenceKind reference
                let! check = ModelForecasts.rederive models store disclosure scope principal surface id

                match check with
                | ModelForecastHolds record ->
                    return reference, GroundingForecast(NarrativeForecasts.statement surface record.Record), Some record
                | ModelForecastMoved successor -> return reference, GroundingSuperseded successor, None
                | ModelForecastWithheld policyRef -> return reference, GroundingWithheld policyRef, None
                | ModelForecastRefused _ -> return reference, GroundingUnresolved, None
        }

    /// The re-read of the `view:` references of one pass, for `principal` at
    /// `surface`, by reference id: the references are `references`, and what
    /// two of them both read is read once where the kind offers it
    /// (`IViewCitationPassKind`). One pass's own; `None` with no view kind.
    let recheckingViews
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (references: string list)
        : (string -> Async<ViewCitationCheck>) option =
        viewKind
        |> Option.map (function
            | :? IViewCitationPassKind as views ->
                let ids =
                    references
                    |> List.filter isView
                    |> List.map (NarrativeGrounding.referenceKind >> snd)

                views.Pass(scope, principal, surface, ids)
            | views -> fun id -> views.Recheck(scope, principal, surface, id))

    /// A `view:` reference, read again by its pass's `recheck`
    /// (`recheckingViews`), and its record when it holds. A view whose version
    /// moved is superseded; a refusal is unresolved, its reason the view
    /// kind's (`ViewCitation.describe`).
    let resolveView (recheck: (string -> Async<ViewCitationCheck>) option) (reference: string) = async {
        match recheck with
        | None -> return reference, GroundingUnregisteredKind ViewCitation.ReferenceKind, None
        | Some recheck ->
            let _, id = NarrativeGrounding.referenceKind reference
            let! check = recheck id

            match check with
            | ViewCitationHolds record ->
                return
                    reference,
                    GroundingCurrent([ record.Rendering ], Some record.Value, record.PercentAsFraction),
                    Some record
            | ViewCitationMoved _ -> return reference, GroundingSuperseded None, None
            | ViewCitationWithheld policyRef -> return reference, GroundingWithheld policyRef, None
            | ViewCitationRefused _ -> return reference, GroundingUnresolved, None
    }

    /// An `mfact:` reference, re-read from the modelled fact store for
    /// `principal` at `surface`, and the record with its rendering when it
    /// holds. A refusal is unresolved, its reason the kind's
    /// (`ModelledFactCitation.describe`).
    let resolveModelledFact
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (reference: string)
        =
        async {
            match modelledKind with
            | None -> return reference, GroundingUnregisteredKind ModelledFactCitation.ReferenceKind, None
            | Some modelled ->
                let _, id = NarrativeGrounding.referenceKind reference
                let! check = modelled.Recheck(scope, principal, surface, id)

                let admittedRunModes =
                    match box modelled with
                    | :? IModelledFactCitationRunModes as policy -> policy.AdmittedRunModes
                    | _ -> ModelledRunModePolicy.defaults.NarrativeRunModes

                match check with
                | ModelledFactCitationHolds fact when
                    not (ModelledRunModeAdmission.admits admittedRunModes fact.Model.RunMode)
                    ->
                    return reference, GroundingUnapprovedRunMode(ModelRunMode.code fact.Model.RunMode), None
                | ModelledFactCitationHolds fact ->
                    let rendering, value, asFraction = figureOf fact.Metric fact.Value
                    return reference, GroundingCurrent([ rendering ], value, asFraction), Some(fact, rendering)
                | ModelledFactCitationWithheld policyRef -> return reference, GroundingWithheld policyRef, None
                | ModelledFactCitationRefused _ -> return reference, GroundingUnresolved, None
        }

    /// The record of each re-read reference that holds, by reference.
    let recordsOf (resolved: (string * GroundingResolution * 'record option)[]) : Map<string, 'record> =
        resolved
        |> Array.choose (fun (r, _, record) -> record |> Option.map (fun record -> r, record))
        |> Map.ofArray

    let admitsKind (options: GroundingCheckOptions) (kind: string) : bool =
        match options.Narrative with
        | None -> true
        | Some narrative -> narrative.ReferenceKinds.Contains kind

    /// How every reference `document` cites (whose kind `options` admits)
    /// resolves in `scope` for `principal` at `surface`, the subject of each
    /// current Fact and published model output, the labels that name the
    /// subject of each of those and of each view figure, and the record of each
    /// authorised calculation, declared or model-backed forecast, view figure
    /// and published model output that holds. References of kinds the narrative
    /// does not declare are skipped before any store is read and refused by
    /// `NarrativeGrounding.judgeWith`.
    let resolving
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        =
        async {
            let references =
                NarrativeGrounding.references document
                |> List.filter (fun r -> admitsKind options (fst (NarrativeGrounding.referenceKind r)))

            let factIds, declared =
                references
                |> List.partition (fun r -> fst (NarrativeGrounding.referenceKind r) = NarrativeGrounding.FactKind)

            let calculated, declared = declared |> List.partition isCalculation
            let forecast, declared = declared |> List.partition isForecast
            let modelled, forecast = forecast |> List.partition isModelForecast
            let viewed, declared = declared |> List.partition isView
            let published, declared = declared |> List.partition isModelledFact

            let! facts, subjects = resolveFacts scope principal surface factIds

            let! others =
                declared
                |> List.map (resolveDeclared scope.ScopeId principal)
                |> Async.Sequential

            let! derived =
                calculated
                |> List.map (resolveCalculation scope principal surface)
                |> Async.Sequential

            let! fitted =
                forecast
                |> List.map (resolveForecast scope principal surface)
                |> Async.Sequential

            let! scored =
                modelled
                |> List.map (resolveModelForecast scope principal surface)
                |> Async.Sequential

            let recheck = recheckingViews scope principal surface viewed
            let! read = viewed |> List.map (resolveView recheck) |> Async.Sequential

            let! reread =
                published
                |> List.map (resolveModelledFact scope principal surface)
                |> Async.Sequential

            let resolutions =
                Map.fold
                    (fun acc k v -> Map.add k v acc)
                    (Map.ofArray (
                        Array.concat [
                            others
                            derived |> Array.map (fun (r, g, _) -> r, g)
                            fitted |> Array.map (fun (r, g, _) -> r, g)
                            scored |> Array.map (fun (r, g, _) -> r, g)
                            read |> Array.map (fun (r, g, _) -> r, g)
                            reread |> Array.map (fun (r, g, _) -> r, g)
                        ]
                    ))
                    facts

            let publishedRecords = recordsOf reread

            let viewRecords = recordsOf read

            // A published model output is about a subject as a Fact is.
            let subjects =
                publishedRecords
                |> Map.fold (fun acc reference (fact: ModelledFact, _) -> Map.add reference fact.Subject acc) subjects

            // A view point's subject names a label and is not among
            // `subjects`, which the structural count counts.
            let names =
                viewRecords
                |> Map.fold
                    (fun acc reference record -> Map.add reference (NarrativeGrounding.namesOf None record.Subject) acc)
                    (subjects
                     |> Map.map (fun _ s -> NarrativeGrounding.namesOf (Some s.Hierarchy) s.Path))

            let resolve reference =
                resolutions.TryFind reference |> Option.defaultValue GroundingUnresolved

            return
                resolve,
                (subjects.TryFind >> Option.map Fact.subjectRendering),
                names,
                recordsOf derived,
                recordsOf fitted,
                recordsOf scored,
                viewRecords,
                publishedRecords
        }

    /// A resolution as a door past publication reads it: a current figure (a
    /// forecast's statement included) admits; everything else withholds.
    let verdictOf (resolution: GroundingResolution) : CitationVerdict =
        match resolution with
        | GroundingCurrent _
        | GroundingForecast _ -> CitationVerdict.Disclosable
        | GroundingWithheld policyRef -> CitationVerdict.Withheld policyRef
        | GroundingUnapprovedRunMode _ -> CitationVerdict.Unresolved
        | GroundingSuperseded _ -> CitationVerdict.Superseded
        | GroundingUnresolved -> CitationVerdict.Unresolved
        | GroundingUnregisteredKind kind -> CitationVerdict.KindUncomposed kind

    /// Each citation judged at `surface` by the authority its kind names: a
    /// Fact by the disclosure gate alone, every other kind read again exactly
    /// as the check reads it. A kind this gate holds no resolver for, and a
    /// session commitment, is not judged (`CitationDisclosure.uncomposed`).
    let disclose
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (citations: NarrativeFacts.CitationRef list)
        =
        async {
            let citations = List.distinct citations

            // A Fact is judged by the disclosure gate alone, as the fact gate's
            // own citation gate judges it.
            let! facts =
                match
                    citations
                    |> List.filter (function
                        | NarrativeFacts.CitationRef.Fact _ -> true
                        | _ -> false)
                with
                | [] -> async.Return Map.empty
                | cited -> (CitationDisclosure.ofFactGate disclosure).Disclose(scope, principal, surface, cited)

            let recheck =
                citations
                |> List.map NarrativeFacts.CitationRef.render
                |> recheckingViews scope principal surface

            let reread (citation: NarrativeFacts.CitationRef) resolve = async {
                let! (_, resolution, _) = resolve scope principal surface (NarrativeFacts.CitationRef.render citation)
                return verdictOf resolution
            }

            let! judged =
                citations
                |> List.map (fun citation -> async {
                    let reference = NarrativeFacts.CitationRef.render citation

                    let! verdict =
                        match citation with
                        | NarrativeFacts.CitationRef.Fact _ ->
                            async.Return(CitationDisclosure.verdictFor facts citation)
                        | NarrativeFacts.CitationRef.Calc _ when isCalculation reference ->
                            reread citation resolveCalculation
                        | NarrativeFacts.CitationRef.Forecast _ when isModelForecast reference ->
                            reread citation resolveModelForecast
                        | NarrativeFacts.CitationRef.Forecast _ when isForecast reference ->
                            reread citation resolveForecast
                        | NarrativeFacts.CitationRef.ModelledFact _ when isModelledFact reference ->
                            reread citation resolveModelledFact
                        | NarrativeFacts.CitationRef.View _ when isView reference ->
                            reread citation (fun _ _ _ -> resolveView recheck)
                        | NarrativeFacts.CitationRef.Knowledge _ when
                            kindsByName.ContainsKey NarrativeFacts.CitationRef.KnowledgeKind
                              ->
                              async {
                                  let! _, resolution = resolveDeclared scope.ScopeId principal reference
                                  return verdictOf resolution
                              }
                        | other -> async.Return(CitationDisclosure.uncomposed other)

                    return citation, verdict
                })
                |> Async.Sequential

            return Map.ofArray judged
        }

    let checkWith
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (document: NarrativeDocument)
        (options: GroundingCheckOptions)
        =
        async {
            let! resolve, subjectOf, names, _, _, _, _, _ = resolving scope principal surface options document

            return
                NarrativeGrounding.judgeNaming policy resolve subjectOf names options document
                |> fst
        }

    let certificateOf (citedFactIds: string list) (certificate: GroundingCertificate) : NarrativeGroundingCertificate = {
        Root = certificate.Body.Root
        Digest = GroundingCertificate.certificateDigest certificate.Body
        KeyId = certificate.Body.DeploymentKeyId
        IssuedAt = certificate.Body.IssuedAt
        CitedFactIds = citedFactIds
        CertificateJson = CertificateEnvelope.predicateJson certificate
    }

    let issue (scope: ResolvedScope) (principal: string) (citedFactIds: string list) (subject: CertificateSubject) = async {
        let! issued = issuer.Issue(scope, principal, subject, FactNarrativeGroundingGate.CertificateDepth)

        return
            issued
            |> Result.map (certificateOf citedFactIds)
            |> Result.mapError CertificateError.describe
    }

    let movedSource (movedAtTicks: int64) (detail: string option) : NarrativeFacts.BitemporalMovedSource = {
        NarrativeFacts.BitemporalMovedSource.MovedAtTicks = movedAtTicks
        NarrativeFacts.BitemporalMovedSource.Detail = detail
    }

    let inspectBitemporal
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (_asOf: DateTimeOffset option)
        (citations: NarrativeFacts.CitationRef list)
        : Async<NarrativeSupersession.BitemporalCitationInspection> =
        async {
            let distinctCitations = List.distinct citations

            let directFactRefs, nonFactRefs =
                distinctCitations
                |> List.partition (function
                    | NarrativeFacts.CitationRef.Fact _ -> true
                    | _ -> false)

            let directFactIds =
                directFactRefs
                |> List.choose (function
                    | NarrativeFacts.CitationRef.Fact id -> Some id
                    | _ -> None)

            let rewriteViewVersion (referenceId: string) (newVersion: string) : string option =
                let atIdx = referenceId.IndexOf('@')

                if atIdx <= 0 then
                    None
                else
                    let slashIdx = referenceId.IndexOf('/', atIdx + 1)

                    if slashIdx > atIdx + 1 then
                        Some(
                            referenceId.Substring(0, atIdx + 1)
                            + newVersion
                            + referenceId.Substring slashIdx
                        )
                    else
                        None

            // A reference whose view moved is asked again under the version the
            // view is at, so it shares the pass's reads.
            let recheck =
                nonFactRefs
                |> List.map NarrativeFacts.CitationRef.render
                |> recheckingViews scope principal surface

            let! nonFactOutcomes =
                nonFactRefs
                |> List.map (fun citation -> async {
                    let rendered = NarrativeFacts.CitationRef.render citation

                    match citation with
                    | NarrativeFacts.CitationRef.Calc calcRefId when isCalculation rendered ->
                        let! check =
                            NarrativeCalculations.rederive
                                calculations
                                store
                                disclosure
                                registry
                                scope
                                principal
                                surface
                                calcRefId

                        let parsedInputs, declMoved =
                            match CalculationDeclaration.parseReference calcRefId with
                            | Some(name, ver, ids, _) ->
                                let movedVer =
                                    calculations.Declarations
                                    |> List.tryFind (fun d -> d.Name = name)
                                    |> Option.exists (fun d -> d.Version <> ver)

                                ids, movedVer
                            | None -> [], false

                        match check with
                        | CalculationWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | CalculationRefused _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None
                        | CalculationHolds _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                parsedInputs,
                                None,
                                None
                        | CalculationMoved successor ->
                            let moved =
                                if declMoved || parsedInputs.IsEmpty then
                                    Some(rendered, movedSource 0L successor)
                                else
                                    None

                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                parsedInputs,
                                moved,
                                None

                    | NarrativeFacts.CitationRef.Forecast _ when isModelForecast rendered ->
                        let! _, resolution, _ = resolveModelForecast scope principal surface rendered

                        match resolution with
                        | GroundingWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | GroundingForecast _
                        | GroundingCurrent _ ->
                            return citation, NarrativeSupersession.BitemporalCitationVerdict.Admitted, [], None, None
                        | GroundingSuperseded successor ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                [],
                                Some(rendered, movedSource 0L successor),
                                None
                        | _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None

                    | NarrativeFacts.CitationRef.Forecast fcstRefId when isForecast rendered ->
                        let! check =
                            NarrativeForecasts.rederive
                                forecasts
                                store
                                disclosure
                                registry
                                scope
                                principal
                                surface
                                fcstRefId

                        match check with
                        | ForecastWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | ForecastRefused _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None
                        | ForecastHolds record ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                record.Inputs,
                                None,
                                None
                        | ForecastMoved successor ->
                            let rawId = fcstRefId.Split('?')[0]

                            let! seriesInputs, declMoved, extensionMovedTicks =
                                match ForecastDeclaration.parseReference rawId with
                                | Some(name, ver, series, _, _, _, citedTicks, _) -> async {
                                    let movedVer =
                                        NarrativeForecasts.tryFind name forecasts
                                        |> Option.exists (fun d -> d.Version <> ver)

                                    let baseQuery = FactQuery.forSubjectMetric series.Subject (MetricRef series.Metric)

                                    let citedQuery =
                                        if
                                            citedTicks >= DateTime.MinValue.Ticks
                                            && citedTicks <= DateTime.MaxValue.Ticks
                                        then
                                            FactQuery.asOf (DateTime(citedTicks, DateTimeKind.Utc)) baseQuery
                                        else
                                            baseQuery

                                    let! factsAtCite = store.Query(scope, citedQuery) |> FactStoreResult.orRaiseAsync
                                    let! currentSeries = store.Query(scope, baseQuery) |> FactStoreResult.orRaiseAsync
                                    let citedIds = factsAtCite |> List.map _.FactId |> Set.ofList

                                    let addedTicks =
                                        currentSeries
                                        |> List.choose (fun f ->
                                            if
                                                citedIds.Contains f.FactId
                                                || (f.Supersedes |> Option.exists citedIds.Contains)
                                            then
                                                None
                                            else
                                                Some(
                                                    DateTimeOffset(Instant.toDateTime f.AsOf, TimeSpan.Zero).UtcTicks
                                                ))

                                    let extTicks =
                                        if addedTicks.IsEmpty then
                                            None
                                        else
                                            Some(List.min addedTicks)

                                    return factsAtCite |> List.map _.FactId |> List.distinct, movedVer, extTicks
                                  }
                                | None -> async.Return([], true, None)

                            let moved =
                                if declMoved || seriesInputs.IsEmpty then
                                    Some(rendered, movedSource 0L successor)
                                else
                                    match extensionMovedTicks with
                                    | Some ticks -> Some(rendered, movedSource ticks successor)
                                    | None -> None

                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                seriesInputs,
                                moved,
                                None

                    | NarrativeFacts.CitationRef.View viewRefId when isView rendered ->
                        let recheck = recheck.Value
                        let! check = recheck viewRefId

                        match check with
                        | ViewCitationWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | ViewCitationRefused _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None
                        | ViewCitationHolds record ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                record.Inputs,
                                None,
                                None
                        | ViewCitationMoved newVer ->
                            let! withheldAtNew, movedInputs =
                                match rewriteViewVersion viewRefId newVer with
                                | Some candidateId -> async {
                                    let! rechecked = recheck candidateId

                                    match rechecked with
                                    | ViewCitationWithheld policyRef -> return Some policyRef, []
                                    | ViewCitationHolds recAtNew -> return None, recAtNew.Inputs
                                    | _ -> return None, []
                                  }
                                | None -> async.Return(None, [])

                            match withheldAtNew with
                            | Some policyRef ->
                                return
                                    citation,
                                    NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                    [],
                                    None,
                                    None
                            | None ->
                                return
                                    citation,
                                    NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                    movedInputs,
                                    Some(rendered, movedSource 0L (Some("version " + newVer))),
                                    None

                    | NarrativeFacts.CitationRef.ModelledFact _ when isModelledFact rendered ->
                        let! _, resolution, _ = resolveModelledFact scope principal surface rendered

                        match resolution with
                        | GroundingCurrent _ ->
                            return citation, NarrativeSupersession.BitemporalCitationVerdict.Admitted, [], None, None
                        | GroundingWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None

                    | NarrativeFacts.CitationRef.Knowledge _ when
                        kindsByName.ContainsKey NarrativeFacts.CitationRef.KnowledgeKind
                        ->
                        let! _, resolution = resolveDeclared scope.ScopeId principal rendered

                        match resolution with
                        | GroundingCurrent _ ->
                            return citation, NarrativeSupersession.BitemporalCitationVerdict.Admitted, [], None, None
                        | GroundingWithheld policyRef ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef),
                                [],
                                None,
                                None
                        | GroundingSuperseded successor ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Admitted,
                                [],
                                None,
                                Some(rendered, movedSource 0L successor)
                        | _ ->
                            return
                                citation,
                                NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved",
                                [],
                                None,
                                None

                    | other ->
                        return
                            citation,
                            NarrativeSupersession.BitemporalCitationVerdict.Denied(
                                CitationDisclosure.describe other (CitationDisclosure.uncomposed other)
                            ),
                            [],
                            None,
                            None
                })
                |> Async.Sequential

            let derivedInputsMap =
                nonFactOutcomes
                |> Array.choose (fun (c, _, inputs, _, _) -> if List.isEmpty inputs then None else Some(c, inputs))
                |> Map.ofArray

            let movedViewsMap =
                nonFactOutcomes |> Array.choose (fun (_, _, _, mv, _) -> mv) |> Map.ofArray

            let supersededKnowledgeMap =
                nonFactOutcomes |> Array.choose (fun (_, _, _, _, sk) -> sk) |> Map.ofArray

            let allRootFactIds =
                directFactIds
                @ (nonFactOutcomes
                   |> Array.toList
                   |> List.collect (fun (_, _, inputs, _, _) -> inputs))
                |> List.distinct

            let! chains =
                allRootFactIds
                |> List.map (fun fid -> async {
                    let! chain = store.QuerySupersessionChain(scope, fid) |> FactStoreResult.orRaiseAsync
                    return fid, chain
                })
                |> Async.Sequential

            let allChainFacts =
                chains |> Array.toList |> List.collect snd |> List.distinctBy _.FactId

            let factIdsToCheck =
                (directFactIds @ (allChainFacts |> List.map _.FactId)) |> List.distinct

            let! checkedVerdicts =
                if factIdsToCheck.IsEmpty then
                    async.Return Map.empty
                else
                    disclosure.Check(scope, principal, surface, factIdsToCheck)

            let successorMap =
                let explicitEdges =
                    allChainFacts
                    |> List.choose (fun f -> f.Supersedes |> Option.map (fun pred -> pred, f.FactId))

                let adjacentEdges =
                    chains
                    |> Array.toList
                    |> List.collect (fun (_, ch) -> ch |> List.pairwise |> List.map (fun (a, b) -> a.FactId, b.FactId))

                (adjacentEdges @ explicitEdges) |> Map.ofList

            let factNodes =
                allChainFacts
                |> List.map (fun f ->
                    let rendering, _, _ = figureOf f.Metric f.Value

                    let node: NarrativeFacts.BitemporalFactNode = {
                        NarrativeFacts.BitemporalFactNode.FactId = f.FactId
                        AsOfTicks = DateTimeOffset(Instant.toDateTime f.AsOf, TimeSpan.Zero).UtcTicks
                        SupersededBy = successorMap.TryFind f.FactId
                        Rendering = Some rendering
                        Disclosable = (checkedVerdicts.TryFind f.FactId = Some FactDisclosable)
                    }

                    f.FactId, node)
                |> Map.ofList

            let factVerdicts =
                directFactRefs
                |> List.map (fun citation ->
                    match citation with
                    | NarrativeFacts.CitationRef.Fact fid ->
                        match checkedVerdicts.TryFind fid with
                        | Some FactDisclosable -> citation, NarrativeSupersession.BitemporalCitationVerdict.Admitted
                        | Some(FactNotDisclosable policyRef) ->
                            citation, NarrativeSupersession.BitemporalCitationVerdict.Denied("policy " + policyRef)
                        | None -> citation, NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved"
                    | _ -> citation, NarrativeSupersession.BitemporalCitationVerdict.Denied "unresolved")

            let allVerdicts =
                (nonFactOutcomes |> Array.toList |> List.map (fun (c, v, _, _, _) -> c, v))
                @ factVerdicts
                |> Map.ofList

            let snapshot: NarrativeFacts.CitationStalenessSnapshot = {
                NarrativeFacts.CitationStalenessSnapshot.Facts = factNodes
                DerivedInputs = derivedInputsMap
                MovedViews = movedViewsMap
                SupersededKnowledge = supersededKnowledgeMap
            }

            let inspection: NarrativeSupersession.BitemporalCitationInspection = {
                NarrativeSupersession.BitemporalCitationInspection.Verdicts = allVerdicts
                Snapshot = snapshot
            }

            return inspection
        }

    /// The certificate chain depth — deep enough to reach a Fact's input
    /// data from the narrative at the root.
    static member CertificateDepth = 8

    /// The gate with no authorised calculation, no declared forecast and no
    /// model line.
    new(store, disclosure, registry, kinds, issuer, policy) =
        FactNarrativeGroundingGate(
            store,
            disclosure,
            registry,
            kinds,
            issuer,
            policy,
            NarrativeCalculations.empty,
            NarrativeForecasts.empty,
            None
        )

    /// The gate with no declared forecast and no model line.
    new(store, disclosure, registry, kinds, issuer, policy, calculations) =
        FactNarrativeGroundingGate(
            store,
            disclosure,
            registry,
            kinds,
            issuer,
            policy,
            calculations,
            NarrativeForecasts.empty,
            None
        )

    /// The gate with no model line.
    new(store, disclosure, registry, kinds, issuer, policy, calculations, forecasts) =
        FactNarrativeGroundingGate(store, disclosure, registry, kinds, issuer, policy, calculations, forecasts, None)

    interface IInstructedNarrativeGroundingGate with
        member _.CheckWith(scope, principal, surface, document, options) =
            checkWith scope principal surface document options

        // The admissions are derived here, from the document being sealed,
        // rather than taken from the caller: the gate is what admitted them,
        // and a certificate signs what the gate admits. `citations` is the
        // caller's record of the verdict, and a disagreement is refused
        // rather than sealed either way.
        member _.CertifyWith(scope, principal, surface, narrativeId, document, options, citations) = async {
            let! resolve, subjectOf, names, records, forecastRecords, modelRecords, viewRecords, publishedRecords =
                resolving scope principal surface options document

            let judged =
                NarrativeGrounding.judgeNaming policy resolve subjectOf names options document

            match NarrativeGrounding.sealing judged with
            | Error offences ->
                return
                    Error(
                        sprintf
                            "the narrative no longer passes the grounding gate (%d offence(s): %s)"
                            (List.length offences)
                            (offences |> List.map GroundingOffence.describe |> String.concat "; ")
                    )
            | Ok admissions ->
                // A calculation the gate derived is sealed with its operator,
                // inputs, rounding, format and result; a forecast it fitted,
                // with its method, inputs, as-of, horizon, points and backtest;
                // a model-backed one, with its line, artifact, as-of and the support
                // its inputs lay inside; a view figure it read again, with the
                // view, its arguments, the read, the point and its facts; a
                // published model output it read again, with what it is about
                // and its model's provenance.
                let admissions =
                    admissions
                    |> List.map (fun admission ->
                        match records.TryFind admission.Reference, forecastRecords.TryFind admission.Reference with
                        | Some record, _ when admission.Kind = AuthorisedCalculation.ReferenceKind ->
                            NarrativeCalculations.admission admission.Location record
                        | _, Some record when admission.Kind = DeclaredForecast.ReferenceKind ->
                            NarrativeForecasts.admission admission.Location record
                        | _ when admission.Kind = DeclaredForecast.ReferenceKind ->
                            match modelRecords.TryFind admission.Reference with
                            | Some record -> ModelForecasts.admission admission.Location record
                            | None -> admission
                        | _ when admission.Kind = ViewCitation.ReferenceKind ->
                            match viewRecords.TryFind admission.Reference with
                            | Some record -> ViewCitation.admission admission.Location record
                            | None -> admission
                        | _ when admission.Kind = ModelledFactCitation.ReferenceKind ->
                            match publishedRecords.TryFind admission.Reference with
                            | Some(fact, rendering) ->
                                ModelledFactCitation.admission admission.Location admission.Reference rendering fact
                            | None -> admission
                        | _ -> admission)

                let found = admissions |> List.map _.Reference |> set

                let declared (kind: string) =
                    kind = AuthorisedCalculation.ReferenceKind
                    || kind = DeclaredForecast.ReferenceKind
                    || kind = ViewCitation.ReferenceKind
                    || kind = ModelledFactCitation.ReferenceKind
                    || kind = NarrativeCitation.KnowledgeKind

                let recorded =
                    NarrativeCitation.admissions citations
                    @ (citations |> List.filter (fun c -> declared c.ReferenceKind))
                    |> List.map _.Reference
                    |> set

                if found <> recorded then
                    return
                        Error(
                            sprintf
                                "the admissions the gate finds (%s) are not the ones the verdict records (%s)"
                                (found |> String.concat ", ")
                                (recorded |> String.concat ", ")
                        )
                else
                    // A calculation's, a forecast's or a view figure's inputs
                    // are cited Facts too: the chain reaches each one's lineage.
                    let citedFactIds =
                        NarrativeCitation.factIds citations
                        @ (admissions
                           |> List.filter (fun a ->
                               a.Kind = AuthorisedCalculation.ReferenceKind
                               || a.Kind = DeclaredForecast.AdmissionKind
                               || a.Kind = ViewCitation.ReferenceKind)
                           |> List.collect (fun a ->
                               CertificateAdmission.attribute CertificateAdmission.InputsAttribute a
                               |> Option.defaultValue []))
                        |> List.distinct

                    return!
                        issue
                            scope
                            principal
                            citedFactIds
                            (AdmittedNarrativeCertificate(narrativeId, citedFactIds, admissions))
        }

    interface NarrativeSupersession.IBitemporalCitationInspector with
        member _.Inspect(scope, principal, surface, asOf, citations) =
            inspectBitemporal scope principal surface asOf citations

    interface ICitationDisclosureGate with
        member _.Disclose(scope, principal, surface, citations) =
            disclose scope principal surface citations

    interface INarrativeGroundingGate with
        member _.Check(scope, principal, surface, document) =
            checkWith scope principal surface document GroundingCheckOptions.none

        member _.Certify(scope, principal, narrativeId, citedFactIds) =
            issue scope principal citedFactIds (NarrativeCertificate(narrativeId, citedFactIds))

module FactNarrativeGroundingGate =
    /// The gate over the composed fact tier, under the default policy.
    let create
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (kinds: ICitableReferenceKind list)
        (issuer: IGroundingCertificateIssuer)
        : INarrativeGroundingGate =
        FactNarrativeGroundingGate(store, disclosure, registry, kinds, issuer, NarrativeGrounding.defaultPolicy)
        :> INarrativeGroundingGate

    /// The gate under an explicit policy (another language's number words, or
    /// period labels declared with `NarrativeGrounding.withPeriodLabels`). The
    /// other constructors here declare no period label; the composed gate
    /// reads `FactsComposeOptions.PeriodLabels`.
    let createWithPolicy
        (policy: GroundingPolicy)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (kinds: ICitableReferenceKind list)
        (issuer: IGroundingCertificateIssuer)
        : INarrativeGroundingGate =
        FactNarrativeGroundingGate(store, disclosure, registry, kinds, issuer, policy) :> INarrativeGroundingGate

    /// The gate under the default policy, deriving every `calc:` reference
    /// again against `calculations` (empty, it is `create`'s gate).
    let createWithCalculations
        (calculations: NarrativeCalculations)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (kinds: ICitableReferenceKind list)
        (issuer: IGroundingCertificateIssuer)
        : INarrativeGroundingGate =
        FactNarrativeGroundingGate(
            store,
            disclosure,
            registry,
            kinds,
            issuer,
            NarrativeGrounding.defaultPolicy,
            calculations
        )
        :> INarrativeGroundingGate

    /// The gate under the default policy, deriving every `calc:` reference
    /// again against `calculations` and fitting every `fcst:` reference again
    /// against `forecasts` (both empty, it is `create`'s gate).
    let createWithDeclarations
        (calculations: NarrativeCalculations)
        (forecasts: NarrativeForecasts)
        (store: IFactStore)
        (disclosure: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (kinds: ICitableReferenceKind list)
        (issuer: IGroundingCertificateIssuer)
        : INarrativeGroundingGate =
        FactNarrativeGroundingGate(
            store,
            disclosure,
            registry,
            kinds,
            issuer,
            NarrativeGrounding.defaultPolicy,
            calculations,
            forecasts
        )
        :> INarrativeGroundingGate