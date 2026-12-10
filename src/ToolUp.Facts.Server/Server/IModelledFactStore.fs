// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Text.Json
open Fuaran.Facts
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform

// ─── IModelledFactStore ──────────────────────────────────────────────
//
// The store of published model outputs: `Fuaran.Facts.ModelledFact`
// records, each carrying the provenance of the model run that produced it
// (model id, vintage, specification and dataset-vintage hashes, provider,
// run mode). A modelled fact is never an observed `Fact`, and the two are
// kept apart three ways, each enough on its own:
//
//  - by TYPE: this seam takes and answers `ModelledFact` only, and
//    `IFactStore` takes and answers `Fact` only;
//  - by STORAGE: a store of this seam keeps its records where no observed
//    store reads (the blob store under `_modelled_facts/`, beside, never
//    under, `_facts/`; the relational store in a table of its own);
//  - by ENCODING: a record is written in the specification's
//    `"modelled-fact"` document kind, which the observed codec refuses, and
//    read back through `ModelledFactWire`, which refuses an observed
//    `"fact"` document — so a record misplaced into the other store's
//    storage is a read fault, never an answer.
//
// Content-addressed and append-only. A modelled fact's id is its identity
// frame (`ModelledFact.computeFor`), verified on every write and every
// read, never trusted. Republishing an identical record is a no-op;
// publishing a DIFFERENT record under a stored id (the frame leaves the
// uncertainty, the evidence's references, the disclosure label and `AsOf`
// outside identity) is refused, never an overwrite. There is no
// supersession: two vintages of one model are two records, and a reader
// chooses between them by `ModelVersion`.
//
// `AsOf` is the producer's: when the model produced the output. The store
// stamps nothing, so the same record has the same bytes in every store.
//
// **Six portability rules (GP 12).** Identity by value (`ResolvedScope`,
// string ids, records); async at every boundary; failure as data (every
// member answers `Result<_, FactStoreError>`); stateless between calls
// (every read recomputes from storage); ordering promised only within one
// scope; and no sub-second promise — `AsOf` is compared at the tick the
// record carries, which the record, not the store, decides.
//
// **Audit (GP 6).** A publish that writes anything appends ONE row to the
// scope's event log under the reserved `_modelled_facts` source module,
// naming the ids it wrote. A publish that writes nothing appends nothing.

/// Read filter for `IModelledFactStore.Query`. Every clause is optional and
/// AND-combined; `ModelledFactQuery.all` returns every modelled fact in scope.
type ModelledFactQuery = {
    /// Restrict to one subject instance.
    Subject: SubjectRef option
    /// Restrict to the subject instances in one branch, decided exactly as
    /// `FactQuery.SubjectBranch` decides it.
    SubjectBranch: SubjectBranch option
    /// Restrict to one metric.
    Metric: MetricRef option
    /// Restrict to records whose `Period` overlaps this extent (half-open,
    /// as every fact store compares periods).
    PeriodOverlaps: TemporalExtent option
    /// Restrict to one model (`ModelProvenance.ModelId`).
    ModelId: string option
    /// Restrict to one vintage of the model fit (`ModelProvenance.ModelVersion`).
    ModelVersion: string option
    /// Restrict to outputs evaluated against one dataset vintage
    /// (`ModelProvenance.DatasetVintageHash`).
    DatasetVintageHash: string option
    /// Restrict to one run mode (`ModelProvenance.RunMode`): a frozen fit, a
    /// preview, or a promoted output.
    RunMode: ModelRunMode option
    /// Admit only records produced at or before this instant
    /// (`ModelledFact.AsOf <= AsOf`). `None` admits every record.
    AsOf: DateTime option
}

/// Construction helpers and the one decision every store filters and orders by.
[<RequireQualifiedAccess>]
module ModelledFactQuery =

    /// The empty query: every modelled fact in scope.
    let all: ModelledFactQuery = {
        Subject = None
        SubjectBranch = None
        Metric = None
        PeriodOverlaps = None
        ModelId = None
        ModelVersion = None
        DatasetVintageHash = None
        RunMode = None
        AsOf = None
    }

    /// Every modelled fact one vintage of one model published.
    let forVintage (modelId: string) (modelVersion: string) : ModelledFactQuery = {
        all with
            ModelId = Some modelId
            ModelVersion = Some modelVersion
    }

    /// Whether `query` admits `fact`. Every store answers through this, so a
    /// clause means one thing in every store. Partially apply it once per read.
    let admits (query: ModelledFactQuery) : ModelledFact -> bool =
        let inBranch =
            match query.SubjectBranch with
            | Some branch -> SubjectBranch.matches branch
            | None -> fun _ -> true

        let visibleAt = query.AsOf |> Option.map (fun t -> (Instant.ofDateTime t).Ticks)

        fun fact ->
            let model = fact.Model

            (query.Subject |> Option.forall ((=) fact.Subject))
            && inBranch fact.Subject
            && (query.Metric |> Option.forall ((=) fact.Metric))
            && (query.PeriodOverlaps
                |> Option.forall (fun p -> p.From < fact.Period.To && fact.Period.From < p.To))
            && (query.ModelId |> Option.forall ((=) model.ModelId))
            && (query.ModelVersion |> Option.forall ((=) model.ModelVersion))
            && (query.DatasetVintageHash |> Option.forall ((=) model.DatasetVintageHash))
            && (query.RunMode |> Option.forall ((=) model.RunMode))
            && (visibleAt |> Option.forall (fun t -> fact.AsOf.Ticks <= t))

    /// The order every store answers a query in: by metric, subject, period
    /// start, model, vintage, then id, each compared ordinally.
    let ordered (facts: ModelledFact list) : ModelledFact list =
        facts
        |> List.sortBy (fun f ->
            struct (f.Metric.Value,
                    Fact.subjectRendering f.Subject,
                    f.Period.From.Ticks,
                    f.Model.ModelId,
                    f.Model.ModelVersion,
                    f.ModelledFactId))

/// The store of published model outputs, separate from `IFactStore` by type
/// and by storage (see the file header). Team-scoped throughout (GP 4): a
/// record published in one scope is structurally unreachable from another.
///
/// Every member answers `Result<_, FactStoreError>`: `Refused` for a publish
/// the store declines before writing anything, `StorageFault` when storage
/// fails, and `IntegrityFault` naming the id a record is held under when
/// that record does not read as a modelled fact or is another record than
/// the one its id names. An empty answer is `Ok []` /
/// `Ok None`, never an error, and a fault is never a shorter answer.
type IModelledFactStore =
    /// Publish model outputs. The whole list is checked before anything is
    /// written: every record's id must be its identity frame and every record
    /// must encode under the specification's rules, and one record that
    /// differs from a stored record under the same id refuses the whole list
    /// (`Refused`, naming the offenders by position). A record identical to a
    /// stored one is a no-op, and one listed twice is published once.
    ///
    /// Answers the records as stored, in the order given, duplicates removed.
    /// A storage fault part-way through leaves what was written written:
    /// republishing the same list is exact by content address. An empty list
    /// is `Ok []`, with no write and no audit row.
    abstract Publish:
        scope: ResolvedScope * facts: ModelledFact list -> Async<Result<ModelledFact list, FactStoreError>>

    /// A modelled fact by its id: `Ok None` when the scope holds none.
    abstract Get: scope: ResolvedScope * modelledFactId: string -> Async<Result<ModelledFact option, FactStoreError>>

    /// Every modelled fact in scope `query` admits (`ModelledFactQuery.admits`),
    /// in `ModelledFactQuery.ordered` order.
    abstract Query: scope: ResolvedScope * query: ModelledFactQuery -> Async<Result<ModelledFact list, FactStoreError>>

/// The audit trail of the modelled fact store.
[<RequireQualifiedAccess>]
module ModelledFactEvents =

    /// `ModuleEvent.SourceModule` of every modelled-fact audit row:
    /// `IEventStore.ReadBySource scope ModelledFactEvents.SourceModule` reads
    /// the trail in isolation from the observed `_facts` trail.
    [<Literal>]
    let SourceModule = "_modelled_facts"

    /// A publish wrote one or more modelled facts.
    [<Literal>]
    let PublishedType = "ModelledFactsPublished"

/// The payload of a `ModelledFactsPublished` audit row.
type ModelledFactsPublishedEvent = {
    /// The ids the publish wrote, in the order given. Records already stored
    /// are not listed: they did not change state.
    Written: string list
    /// How many records the publish found already stored.
    Unchanged: int
}

/// The decisions every `IModelledFactStore` shares: the pre-flight of a
/// publish, the canonical encoding a record is stored in, the comparison a
/// stored record is held to, and the audit row. Both stores in this
/// repository write and read through it, so they cannot drift apart.
[<RequireQualifiedAccess>]
module ModelledFactPublish =

    /// A record that passed the pre-flight, with its canonical encoding.
    type Prepared = {
        /// Where the record first stands in the list the caller published.
        Position: int
        Fact: ModelledFact
        /// The specification's canonical text of `Fact` (`ModelledFactWire.write`).
        Encoded: string
    }

    /// Whether `text` has the shape of a modelled-fact id (64 lower-case hex
    /// digits). A store answers `Ok None` for any other key without reading
    /// storage, so no key can name a place outside the store's own records.
    let isId (text: string) : bool =
        not (isNull text)
        && text.Length = 64
        && text |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))

    /// Check a publish before anything is read or written: each record's id
    /// verified against its frame and its encoding checked under every rule
    /// of the specification, and a record listed twice published once when
    /// the two are identical. Any offender refuses the whole list, named by
    /// position.
    let prepare (facts: ModelledFact list) : Result<Prepared list, FactStoreError> =
        let checkedFacts =
            facts
            |> List.mapi (fun i fact ->
                match ModelledFact.verifyId fact |> Result.bind ModelledFactWire.write with
                | Ok text ->
                    Ok(
                        i,
                        {
                            Position = i
                            Fact = fact
                            Encoded = text
                        }
                    )
                | Error refusal -> Error(sprintf "#%d %s: %s" i fact.ModelledFactId (Refusal.describe refusal)))

        let defects =
            checkedFacts
            |> List.choose (function
                | Error defect -> Some defect
                | Ok _ -> None)

        let prepared =
            checkedFacts
            |> List.choose (function
                | Ok entry -> Some entry
                | Error _ -> None)

        let conflicts =
            prepared
            |> List.groupBy (fun (_, p) -> p.Fact.ModelledFactId)
            |> List.choose (fun (id, entries) ->
                match entries |> List.map (fun (_, p) -> p.Encoded) |> List.distinct with
                | [ _ ] -> None
                | _ ->
                    Some(
                        sprintf
                            "#%s %s: listed more than once with different contents"
                            (entries |> List.map (fst >> string) |> String.concat ",#")
                            id
                    ))

        match defects @ conflicts with
        | [] -> Ok(prepared |> List.map snd |> List.distinctBy _.Fact.ModelledFactId)
        | offenders ->
            Error(
                FactStoreError.Refused(
                    sprintf
                        "modelled fact publish refused, nothing written: %d of %d records cannot be published — %s"
                        (List.length offenders)
                        (List.length facts)
                        (String.concat "; " offenders)
                )
            )

    /// Read a stored record from its canonical text, verifying its kind, every
    /// rule and its id. An observed `"fact"` document is refused.
    let read (text: string) : Result<ModelledFact, Refusal> = ModelledFactWire.readText text

    /// Whether a stored record is the prepared one, compared by canonical
    /// encoding: equal bytes, never equal identity frames alone.
    let sameAsStored (prepared: Prepared) (stored: ModelledFact) : bool =
        match ModelledFactWire.write stored with
        | Ok text -> text = prepared.Encoded
        | Error _ -> false

    /// Hold a publish's prepared records against what is stored under their
    /// ids (`None` where nothing is): the records to write, the stored records
    /// that already match, and — when any stored record differs — the refusal
    /// of the whole publish, naming each offender by position.
    let reconcile
        (total: int)
        (found: (Prepared * ModelledFact option) list)
        : Result<Prepared list * ModelledFact list, FactStoreError> =
        let offenders =
            found
            |> List.choose (fun (p, stored) ->
                match stored with
                | Some s when not (sameAsStored p s) ->
                    Some(
                        sprintf
                            "#%d %s: a different modelled fact is already stored under this id"
                            p.Position
                            s.ModelledFactId
                    )
                | _ -> None)

        match offenders with
        | [] ->
            Ok(
                found |> List.choose (fun (p, stored) -> if stored.IsNone then Some p else None),
                found |> List.choose snd
            )
        | _ ->
            Error(
                FactStoreError.Refused(
                    sprintf
                        "modelled fact publish refused, nothing written: %d of %d records differ from what is stored — %s"
                        (List.length offenders)
                        total
                        (String.concat "; " offenders)
                )
            )

    /// The records a publish answers: each prepared record as stored, in the
    /// order prepared — the stored copy where one matched, else the record written.
    let answer (prepared: Prepared list) (matched: ModelledFact list) : ModelledFact list =
        let stored = matched |> List.map (fun f -> f.ModelledFactId, f) |> Map.ofList

        prepared
        |> List.map (fun p -> stored |> Map.tryFind p.Fact.ModelledFactId |> Option.defaultValue p.Fact)

    /// Append the audit row of a publish that wrote `written` and found
    /// `unchanged` records already stored. Nothing is appended when nothing
    /// was written.
    let audit
        (events: IEventStore)
        (scopeId: string)
        (at: DateTime)
        (written: ModelledFact list)
        (unchanged: int)
        : Async<unit> =
        async {
            if not (List.isEmpty written) then
                do!
                    EventStore.writeOrRaise events {
                        Id = Guid.NewGuid()
                        OccurredAt = at
                        ScopeId = scopeId
                        SourceModule = ModelledFactEvents.SourceModule
                        EventType = ModelledFactEvents.PublishedType
                        Payload =
                            JsonSerializer.Serialize(
                                {
                                    Written = written |> List.map _.ModelledFactId
                                    Unchanged = unchanged
                                },
                                PlatformJson.options
                            )
                    }
        }