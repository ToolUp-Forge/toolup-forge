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
// month, a quarter, a year, or a period the policy declares), or when it
// names the subject of every Fact its row, column or entry cites. Anything
// else in a key position — a free number, a currency figure, a label naming
// a subject the cited Facts are not about — is read as prose, as everywhere
// else. A key is not an admission: it is recorded nowhere and the
// certificate seals nothing for it.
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
// conversation it must carry an interval.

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

/// The tunable half of the gate. Deliberately small: what a number IS may
/// vary by language; what a grounded number must be does not.
type GroundingPolicy = {
    /// Lower-case words that state a quantity. A word in prose matching one
    /// is an unreferenced number.
    NumberWords: Set<string>
    /// The deployment's own period labels (a fiscal period, `FY26 P05`), each
    /// a pattern that must match the whole of a label in a key position. The
    /// calendar forms are periods whatever this holds
    /// (`NarrativeGrounding.isPeriodLabel`); `NarrativeGrounding.withPeriodPatterns`
    /// declares more, ignoring case. Empty by default.
    PeriodPatterns: Regex list
}

module NarrativeGrounding =

    /// The reference kind of a Fact id.
    [<Literal>]
    let FactKind = NarrativeCitation.FactKind

    /// The `Component` prop carrying the references a chart draws from.
    [<Literal>]
    let FactRefsProp = "factRefs"

    /// English cardinals, scale words and multiplicatives. Ordinals
    /// ("first", "third") are left out on purpose: they order, they do not
    /// quantify. "one" is in: "one percent" is a figure, and refusing "one
    /// of the strongest weeks" costs a rewording, never a wrong number.
    let englishNumberWords: Set<string> =
        set [
            "zero"
            "one"
            "two"
            "three"
            "four"
            "five"
            "six"
            "seven"
            "eight"
            "nine"
            "ten"
            "eleven"
            "twelve"
            "thirteen"
            "fourteen"
            "fifteen"
            "sixteen"
            "seventeen"
            "eighteen"
            "nineteen"
            "twenty"
            "thirty"
            "forty"
            "fifty"
            "sixty"
            "seventy"
            "eighty"
            "ninety"
            "hundred"
            "hundreds"
            "thousand"
            "thousands"
            "million"
            "millions"
            "billion"
            "billions"
            "trillion"
            "dozen"
            "dozens"
            "percent"
            "twice"
            "double"
            "doubled"
            "triple"
            "tripled"
            "quadrupled"
            "halved"
        ]

    let defaultPolicy: GroundingPolicy = {
        NumberWords = englishNumberWords
        PeriodPatterns = []
    }

    /// The `Component` prop carrying a chart's axis: a comma-separated list
    /// of tick labels, each a key position.
    [<Literal>]
    let AxisProp = "axis"

    let private normalise (s: string) : string =
        String.Join(" ", s.Split([| ' '; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

    let private wholeLabel (pattern: string) =
        Regex(sprintf "^(?:%s)$" pattern, RegexOptions.CultureInvariant ||| RegexOptions.IgnoreCase)

    // ── Periods ─────────────────────────────────────────────────────

    let private year = @"(?:19|20|21)\d{2}"
    let private isoWeek = @"(?:0?[1-9]|[1-4]\d|5[0-3])"

    /// The calendar periods written with a number the day forms below do not
    /// read: weeks, a numbered month, quarters and a year.
    let private calendarPatterns: Regex list =
        [
            sprintf @"%s-?W%s" year isoWeek // 2026-W32, 2026W32
            sprintf @"(?:W|Wk|Week) ?%s(?: %s)?" isoWeek year // W32, Week 32, Week 32 2026
            sprintf @"%s-(?:0[1-9]|1[0-2])" year // 2026-08
            sprintf @"%s[- ]?Q[1-4]" year // 2026-Q3, 2026 Q3
            sprintf @"Q[1-4](?:[- ]%s)?" year // Q3, Q3 2026, Q3-2026
            year // 2026
        ]
        |> List.map wholeLabel

    let private dayForms = [| "yyyy-MM-dd"; "d MMM yyyy"; "d MMMM yyyy"; "MMM yyyy"; "MMMM yyyy" |]

    /// Is `label`, the whole of it, a period: a calendar day (`2026-08-03`,
    /// `3 Aug 2026`), an ISO week (`2026-W32`, `Week 32`), a month (`2026-08`,
    /// `August 2026`), a quarter (`2026-Q3`, `Q3 2026`), a year from 1900 to
    /// 2199, or a period `policy` declares (`PeriodPatterns`, each matching the
    /// whole label)? Surrounding and repeated spaces are ignored. A free number
    /// (`1250`), a currency figure or a percentage is not a period.
    let isPeriodLabel (policy: GroundingPolicy) (label: string) : bool =
        let l = if isNull label then "" else normalise label

        let whole (r: Regex) =
            let m = r.Match l
            m.Success && m.Index = 0 && m.Length = l.Length

        let calendarDay () =
            match DateTime.TryParseExact(l, dayForms, CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, d -> d.Year >= 1900 && d.Year <= 2199
            | _ -> false

        l <> ""
        && (calendarDay ()
            || List.exists whole calendarPatterns
            || List.exists whole policy.PeriodPatterns)

    /// `policy` with `patterns` declared as periods beside the calendar forms:
    /// regular expressions, each matched against the whole label, ignoring
    /// case (`@"FY\d{2} P(0[1-9]|1[0-3])"` for a thirteen-period year).
    let withPeriodPatterns (patterns: string list) (policy: GroundingPolicy) : GroundingPolicy = {
        policy with
            PeriodPatterns = policy.PeriodPatterns @ List.map wholeLabel patterns
    }

    /// Does `label` name `subject` (a readable subject, `hierarchy/member>member`):
    /// the whole subject, or a trailing run of its members? A label carrying
    /// no letter names no subject.
    let private namesSubject (label: string) (subject: string) : bool =
        let l = normalise label

        l |> Seq.exists Char.IsLetter
        && (subject = l
            || subject.EndsWith(">" + l, StringComparison.Ordinal)
            || subject.EndsWith("/" + l, StringComparison.Ordinal))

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
    type NumberMention = {
        /// Its value when it is a WHOLE number (digits alone, or an English
        /// cardinal from zero to ninety-nine) and nothing marks it as a
        /// figure. `None` for a percentage, a currency amount, a fraction, a
        /// decimal, a signed or grouped figure, an ordinal, a scale word
        /// ("million") or a multiplicative ("doubled"): no admission reaches
        /// those.
        Whole: int option
        /// The words that follow it up to the end of its noun phrase,
        /// stopped by punctuation, another number, a function word or the
        /// fourth word, lower-cased and singularised. "three largest
        /// categories all fell" reads `["largest"; "category"]`.
        Following: string list
    }

    let private cardinals: Map<string, int> =
        [
            "zero"
            "one"
            "two"
            "three"
            "four"
            "five"
            "six"
            "seven"
            "eight"
            "nine"
            "ten"
            "eleven"
            "twelve"
            "thirteen"
            "fourteen"
            "fifteen"
            "sixteen"
            "seventeen"
            "eighteen"
            "nineteen"
        ]
        |> List.mapi (fun i w -> w, i)
        |> Map.ofList

    let private tens: Map<string, int> =
        [ "twenty"; "thirty"; "forty"; "fifty"; "sixty"; "seventy"; "eighty"; "ninety" ]
        |> List.mapi (fun i w -> w, (i + 2) * 10)
        |> Map.ofList

    /// A cardinal written in words: "seven", "forty", "twenty-one".
    let private cardinalValue (word: string) : int option =
        match word.Split '-' with
        | [| w |] ->
            match cardinals.TryFind w with
            | Some v -> Some v
            | None -> tens.TryFind w
        | [| t; u |] ->
            match tens.TryFind t, cardinals.TryFind u with
            | Some t, Some u when u >= 1 && u <= 9 -> Some(t + u)
            | _ -> None
        | _ -> None

    /// Words that end a noun phrase.
    let private phraseStops: Set<string> =
        set [
            "a"
            "all"
            "an"
            "and"
            "are"
            "as"
            "at"
            "be"
            "been"
            "both"
            "but"
            "by"
            "each"
            "for"
            "from"
            "had"
            "has"
            "have"
            "in"
            "into"
            "is"
            "its"
            "of"
            "on"
            "or"
            "over"
            "per"
            "than"
            "that"
            "the"
            "their"
            "these"
            "this"
            "those"
            "to"
            "was"
            "were"
            "which"
            "while"
            "who"
            "with"
        ]

    /// Nouns that make the number before them a currency amount.
    let private currencyNouns: Set<string> =
        set [
            "cent"
            "dollar"
            "euro"
            "franc"
            "penny"
            "pence"
            "pound"
            "rupee"
            "yen"
            "yuan"
        ]

    /// `word` lower-cased and read in the singular: "categories" is
    /// "category", "boxes" is "box", "markets" is "market"; "business" stays.
    let singular (word: string) : string =
        let w = word.ToLowerInvariant()

        if w.Length > 4 && w.EndsWith "ies" then
            w.Substring(0, w.Length - 3) + "y"
        elif
            w.Length > 4
            && (w.EndsWith "sses"
                || w.EndsWith "shes"
                || w.EndsWith "ches"
                || w.EndsWith "xes"
                || w.EndsWith "zes")
        then
            w.Substring(0, w.Length - 2)
        elif
            w.Length > 2
            && w.EndsWith "s"
            && not (w.EndsWith "ss")
            && not (w.EndsWith "us")
            && not (w.EndsWith "is")
        then
            w.Substring(0, w.Length - 1)
        else
            w

    let private tokenPattern =
        Regex(@"(?<num>\p{N}+)|(?<word>\p{L}+(?:[-'’]\p{L}+)*)|(?<other>\S)", RegexOptions.CultureInvariant)

    type private Token =
        | NumToken of text: string * start: int * finish: int
        | WordToken of text: string
        | OtherToken

    /// Every number `text` states, in order: each numeral run and each number
    /// word `policy` names, which are exactly the numbers `statesNumber` sees.
    let mentions (policy: GroundingPolicy) (text: string) : NumberMention list =
        if String.IsNullOrEmpty text then
            []
        else
            let tokens =
                tokenPattern.Matches(text)
                |> Seq.map (fun m ->
                    if m.Groups["num"].Success then
                        NumToken(m.Value, m.Index, m.Index + m.Length)
                    elif m.Groups["word"].Success then
                        WordToken m.Value
                    else
                        OtherToken)
                |> Array.ofSeq

            let isNumberWord (word: string) =
                word.ToLowerInvariant().Split([| '-'; '\''; '’' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.exists policy.NumberWords.Contains

            let wordAt (k: int) =
                if k >= 0 && k < tokens.Length then
                    match tokens[k] with
                    | WordToken w -> Some w
                    | _ -> None
                else
                    None

            let following (i: int) : string list =
                let rec go j acc =
                    match wordAt j with
                    | Some w when
                        List.length acc < 4
                        && not (isNumberWord w)
                        && not (phraseStops.Contains(w.ToLowerInvariant()))
                        ->
                        go (j + 1) (singular w :: acc)
                    | _ -> List.rev acc

                go (i + 1) []

            // "3 percent", "three per cent", "40 pounds": a percentage or a
            // currency amount written with a word after it.
            let unitAfter (i: int) =
                match wordAt (i + 1) |> Option.map singular with
                | Some "percent" -> true
                | Some "per" -> wordAt (i + 2) |> Option.map singular = Some "cent"
                | Some noun -> currencyNouns.Contains noun
                | None -> false

            let charAt (k: int) =
                if k >= 0 && k < text.Length then Some text[k] else None

            // Digits joined to anything but space or ordinary punctuation are
            // a figure: "£40", "-3", "1,200", "3.5", "3%", "1/3", "3m", "3rd",
            // "Q3"; so are digits after a currency code ("GBP 40").
            let markedAsFigure (i: int) (start: int) (finish: int) =
                let joinedBefore =
                    match charAt (start - 1) with
                    | Some c -> Char.IsLetterOrDigit c || Char.IsSymbol c || "-−+.,/".Contains c
                    | None -> false

                let joinedAfter =
                    match charAt finish with
                    | Some c when Char.IsLetterOrDigit c || Char.IsSymbol c || "%‰/".Contains c -> true
                    | Some c when ".,".Contains c -> charAt (finish + 1) |> Option.exists Char.IsDigit
                    | _ -> false

                let currencyCode =
                    match wordAt (i - 1) with
                    | Some w -> w.Length = 3 && w |> Seq.forall Char.IsUpper
                    | None -> false

                joinedBefore || joinedAfter || currencyCode || unitAfter i

            tokens
            |> Array.mapi (fun i token ->
                match token with
                | NumToken(digits, start, finish) ->
                    let whole =
                        if
                            digits |> Seq.forall (fun c -> c >= '0' && c <= '9')
                            && not (markedAsFigure i start finish)
                        then
                            match Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture) with
                            | true, v -> Some v
                            | _ -> None
                        else
                            None

                    Some {
                        Whole = whole
                        Following = following i
                    }
                | WordToken word when isNumberWord word ->
                    Some {
                        Whole =
                            if unitAfter i then
                                None
                            else
                                cardinalValue (word.ToLowerInvariant())
                        Following = following i
                    }
                | _ -> None)
            |> Array.choose id
            |> List.ofArray

    /// Does the instruction state `mention`'s number counting the same thing?
    /// Some number in `instruction` has the same whole value, and the last
    /// word of ITS noun phrase (the noun it counts) is among the words that
    /// follow `mention`: "the three largest categories" echoes "report on the
    /// top 3 categories"; "three markets" and "four categories" do not.
    let echoes (instruction: NumberMention list) (mention: NumberMention) : bool =
        match mention.Whole with
        | None -> false
        | Some value ->
            instruction
            |> List.exists (fun asked ->
                asked.Whole = Some value
                && (match List.tryLast asked.Following with
                    | Some noun -> List.contains noun mention.Following
                    | None -> false))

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

    let private splitRefs (value: string) : string list =
        value.Split([| ','; ' '; ';'; '\n'; '\r'; '\t' |], StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray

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
                    splitRefs value |> List.map (fun r -> CitationClaim(loc, r))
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
    /// is a period (`isPeriodLabel`) or names the subject of every Fact its
    /// row, column or entry cites; it is then neither refused nor admitted.
    /// Otherwise it is prose, judged as above.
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

        let judgeReference (loc: string) (claim: string) (reference: string) (stated: string option) =
            match resolve reference with
            | _ when groundsNoFigure reference stated -> [ offence loc claim (KnowledgeGroundsNoFigure reference) ]
            | GroundingUnresolved -> [ offence loc claim (UnresolvedReference reference) ]
            | GroundingUnregisteredKind kind -> [ offence loc claim (UnregisteredReferenceKind(kind, reference)) ]
            | GroundingWithheld policyRef -> [ offence loc claim (UndisclosableReference(reference, policyRef)) ]
            | GroundingSuperseded head -> [ offence loc claim (SupersededReference(reference, head)) ]
            | GroundingForecast statement -> judgeForecast (offence loc claim) reference stated statement
            | GroundingCurrent(renderings, value, asFraction) ->
                match stated with
                | Some s when not (statesValue s renderings value asFraction) ->
                    let current = renderings |> List.tryHead |> Option.defaultValue "no stated form"
                    [ offence loc claim (MisstatedValue(reference, s, current)) ]
                | _ -> []

        // An authorised calculation or a declared forecast the document cites
        // is an admission too, and so is a passage cited for context: the
        // certificate seals each where it is cited, beside the Facts.
        let calculation (loc: string) (reference: string) : (string * NarrativeCitation) list =
            match referenceKind reference with
            | kind, _ when
                kind = AuthorisedCalculation.ReferenceKind
                || kind = DeclaredForecast.ReferenceKind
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
                    // every Fact its row, column or entry cites. Anything
                    // else is prose.
                    let namesCited =
                        not (List.isEmpty cited)
                        && cited
                           |> List.forall (fun reference -> subjectOf reference |> Option.exists (namesSubject label))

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
        judgeWith policy resolve subjectOf options document |> fst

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
        match judgeWith policy resolve subjectOf options document with
        | Ungrounded offences, _ -> Error offences
        | Grounded _, admitted ->
            Ok(
                admitted
                |> List.map (fun (location, citation) -> CertificateAdmission.ofCitation location citation)
            )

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

    let currentOf (fact: Fact) : GroundingResolution =
        let metric = registry |> Option.bind (fun r -> r.TryGetMetric fact.Metric.Value)
        let rendering = FactRendering.renderFor metric fact.Value

        let value =
            match fact.Value with
            | Scalar d -> Some(DecimalText.toDecimal d)
            | _ -> None

        let asFraction =
            metric |> Option.exists (fun m -> m.DisplayFormat.Style = DisplayStyle.Percent)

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
                                return id, currentOf fact, Some(Fact.subjectRendering fact.Subject)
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
    /// inputs at `surface`, and its record when it holds.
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

    /// How every reference `document` cites resolves in `scope` for
    /// `principal` at `surface`, the subject of each current Fact, and the
    /// record of each authorised calculation and declared forecast that holds.
    let resolving
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (document: NarrativeDocument)
        =
        async {
            let references = NarrativeGrounding.references document

            let factIds, declared =
                references
                |> List.partition (fun r -> fst (NarrativeGrounding.referenceKind r) = NarrativeGrounding.FactKind)

            let calculated, declared = declared |> List.partition isCalculation
            let forecast, declared = declared |> List.partition isForecast
            let modelled, forecast = forecast |> List.partition isModelForecast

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

            let resolutions =
                Map.fold
                    (fun acc k v -> Map.add k v acc)
                    (Map.ofArray (
                        Array.concat [
                            others
                            derived |> Array.map (fun (r, g, _) -> r, g)
                            fitted |> Array.map (fun (r, g, _) -> r, g)
                            scored |> Array.map (fun (r, g, _) -> r, g)
                        ]
                    ))
                    facts

            let records =
                derived
                |> Array.choose (fun (r, _, record) -> record |> Option.map (fun record -> r, record))
                |> Map.ofArray

            let forecastRecords =
                fitted
                |> Array.choose (fun (r, _, record) -> record |> Option.map (fun record -> r, record))
                |> Map.ofArray

            let modelRecords =
                scored
                |> Array.choose (fun (r, _, record) -> record |> Option.map (fun record -> r, record))
                |> Map.ofArray

            let resolve reference =
                resolutions.TryFind reference |> Option.defaultValue GroundingUnresolved

            return resolve, subjects.TryFind, records, forecastRecords, modelRecords
        }

    let checkWith
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (document: NarrativeDocument)
        (options: GroundingCheckOptions)
        =
        async {
            let! resolve, subjectOf, _, _, _ = resolving scope principal surface document
            return NarrativeGrounding.checkWith policy resolve subjectOf options document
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
            let! resolve, subjectOf, records, forecastRecords, modelRecords = resolving scope principal surface document

            match NarrativeGrounding.admissionsWith policy resolve subjectOf options document with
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
                // a model-backed one, with its line, artifact and as-of.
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
                        | _ -> admission)

                let found = admissions |> List.map _.Reference |> set

                let declared (kind: string) =
                    kind = AuthorisedCalculation.ReferenceKind
                    || kind = DeclaredForecast.ReferenceKind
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
                    // A calculation's or a forecast's inputs are cited Facts
                    // too: the chain reaches each one's lineage.
                    let citedFactIds =
                        NarrativeCitation.factIds citations
                        @ (admissions
                           |> List.filter (fun a ->
                               a.Kind = AuthorisedCalculation.ReferenceKind
                               || a.Kind = DeclaredForecast.AdmissionKind)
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

    /// The gate under an explicit policy (another language's number words).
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