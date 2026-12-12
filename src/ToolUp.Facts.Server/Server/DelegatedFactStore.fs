// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── Delegated fact store ────────────────────────────────────────────
//
// A metric population held as a pointer to a table. Three pieces:
//
//   - **the table** — a declared fact table bound to the
//     delegate destination is held as ROWS, kept by period, rather than
//     written as one fact per cell. `DelegateTableWriter` is the
//     `IFactTableWriter` that holds it: the same run lifecycle, validation,
//     watermark, change summary and one audit record as the default writer,
//     and no fact.
//   - **the decorator** — `DelegatedFactStore` is an `IFactStore` over the
//     composed store. A read of a delegated metric is pushed down to the
//     table as a typed `DelegateTableRead`; the rows it returns — the single
//     point-read row, or a ranking bounded by `PopulationQuery.MaxTopK` —
//     are asserted as ordinary facts at that moment, with the run's
//     watermark among their input hashes. A read naming a branch and no
//     subject reads the table's rows in the periods it names and answers
//     them as those facts without asserting any. Every other read passes
//     through untouched, and so does every write.
//   - **the refresh** — a commit advances the delegate's record (one fact in
//     the fact tier naming the run) and walks the facts minted under earlier
//     runs through the invalidation path, so they read as superseded.
//
// **Imported runs.** A run opened with an imported provenance
// keeps it beside the run, and every row of that run is minted through
// `FactTableRunProvenance.rewrite` — so a row under an origin mints an
// `Imported` fact, exactly as the default writer would have written it. The
// certificates a table's runs have imported under are recorded per table, so
// the refresh and the read path retire a quoted imported fact as they retire
// a computed one.
//
// **Declared methods.** A run may declare the method that
// produced it (`FactTableRunOptions.Method`); the delegate keeps it beside the
// run, as it keeps an imported provenance, and every row minted under the run
// names it in its evidence — exactly the token the default writer stamps.
//
// **Rows kept by period.** A commit writes the rows it delivers into chunks
// of its own (`DelegateChunk`, packed by period as the default writer packs
// its own), and the table's head names, per period the table holds, the
// chunk that keeps the period's rows (`DelegatePeriodHead`). A run opened
// with a period slice replaces exactly the committed periods inside its
// slice: it reads their chunks and nothing else, and every other period
// keeps the chunk it is in. The head follows the periods the table holds,
// never its commits; it holds each period's digest because the table's
// content digest is taken over every period, exactly as the default writer
// takes it.
//
// **Attributed rows.** Every stored row names the run that wrote it
// (`DelegateStoredRow.WrittenBy`), and a chunk carries those runs, so a row
// a slice left in place is minted under its own run's watermark, inputs,
// method and provenance, never a later run's.
//
// **Tables stored before rows were kept by period** hold one whole image
// per commit under a head naming every commit. They are read as they are,
// and the table's next commit carries them over: it reads the current image
// once and keeps its carried rows in chunks of its own. Such an image may
// hold rows with no writer; it was always written whole by its own run, so
// its rows are read under that run, and a slice over it is refused by name
// until the `facts-attribute-delegate-rows` operator task records the
// attribution.
//
// **Blocks.** A maintenance call (`DelegatedFactStore.Compact`), never a
// commit, copies each current range of the period index into blocks by
// subject, each carrying its rows' writers and what they mint with, so a read
// of one subject's range reads one block rather than a chunk and a run a
// period. A block's name carries its range's generation: a block of a range
// committed into since is never read, and the range reads as before.
//
// **What the fact tier holds** is the delegate records and exactly what was
// quoted. A subject nobody asked about has no fact.
//
// **Bitemporality.** An append-by-run table keeps every committed row, and
// a record per commit of the periods it replaced, so an `AsOf` read is
// answered from the run that was current then (`Exact`). A value from a run
// that is no longer current cannot be asserted as an ordinary fact —
// asserting it now would make it the CURRENT head of its lineage — so such
// a quote is recorded beside the log as a reconstruction, which `Get` and
// the disclosure gate resolve like any fact. A replace table keeps only its
// latest rows, in storage as in reads: a commit deletes the chunks its head
// no longer names. Its history is `Approximate` and an `AsOf` read is
// refused (GP 9): the population door says so on its error channel, and the
// point door returns a typed `Absent` fact whose reason is the refusal.
//
// **Distributed-ready** under the same terms as the default writer: all
// state lives in the backing blob store (rule 4); the in-process caches
// hold parsed chunks, and images of the earlier layout, keyed by names and
// digests that are immutable once committed.

/// One committed run of a delegated table, as the table's head records it.
type DelegateTableCommit = {
    /// The run's reach — what the coverage narrative and the walks read.
    Run: DelegateRun
    /// What the commit reported to its producer.
    Commit: FactTableCommit
}

/// The head of a delegated table stored before rows were kept by period:
/// every committed run, oldest first, each with one whole image. The last is
/// the current run until the table's next commit carries it over; the rest
/// are what an `AsOf` read of an append-by-run table answers from for the
/// time before that.
type DelegateTableHead = {
    /// Committed runs, in commit order.
    Commits: DelegateTableCommit list
}

/// One stored row of a delegated table, with the run that wrote it. A row
/// stored before rows were attributed reads with `WrittenBy = None` (the
/// member is absent).
type internal DelegateStoredRow = {
    /// Member ids from the hierarchy root down to the table's level.
    Subject: string list
    /// The row's period.
    Period: TemporalExtent
    /// One value per declared column, keyed by metric id.
    Values: Map<string, FactValue>
    /// The run that wrote the row; `None` for a row stored before rows were
    /// attributed, which the image's own run wrote.
    WrittenBy: string option
}

/// Construction and reading of stored rows.
[<RequireQualifiedAccess>]
module internal DelegateStoredRow =

    /// A row written by `runId`.
    let written (runId: string) (row: FactTableRow) : DelegateStoredRow = {
        Subject = row.Subject
        Period = row.Period
        Values = row.Values
        WrittenBy = Some runId
    }

    /// The table row a stored row holds.
    let row (stored: DelegateStoredRow) : FactTableRow = {
        Subject = stored.Subject
        Period = stored.Period
        Values = stored.Values
    }

    /// Whether the row names the run that wrote it. Read through
    /// `Option.isSome`: an absent member deserialises as null, which is `None`.
    let isAttributed (stored: DelegateStoredRow) : bool = Option.isSome stored.WrittenBy

    /// The row's period, as the period layout keys it.
    let period (stored: DelegateStoredRow) : DateTime * DateTime =
        Instant.toDateTime stored.Period.From, Instant.toDateTime stored.Period.To

/// The head of a delegated table kept by period: the current commit, and
/// where the chunk that keeps each period's rows is recorded. A head this
/// release writes names the table's period index (`FactTablePeriodIndex`); a
/// head of the release before holds every period itself.
type internal DelegatePeriodHead = {
    /// The table's current commit.
    Current: DelegateTableCommit
    /// The committed rows by period, in period order: a head of the release
    /// before the period index.
    Periods: FactTablePeriodEntry list option
    /// The root of the table's period index.
    Index: string option
    /// Unique to each write, so every write of the head mints a new etag on
    /// a store that mints etags from the content. `null` in a head of an
    /// earlier release.
    Stamp: string
    /// The sequence from which every head write settled the run of the head
    /// it replaced before replacing it. A head an earlier release wrote has
    /// none, and so neither has a head written by a release that drops it:
    /// a proof that rests on the settling holds only from here on.
    SettledFrom: int64 option
}

/// Rows one commit keeps, each naming its writer, with every writer's run.
type internal DelegateChunk = {
    /// The runs the rows name as their writers.
    Runs: DelegateRun list
    /// The rows, in canonical order.
    Rows: DelegateStoredRow list
}

/// How many of a table's rows one subject has.
type internal DelegateSubjectRows = { Subject: string list; Rows: int }

/// The table's rows by subject, as of a commit: what a commit counts the
/// table's distinct subjects from without reading other periods' rows.
type internal DelegateSubjectTally = {
    /// The commit the tally is of.
    Sequence: int64
    /// Every subject with a row, and how many.
    Subjects: DelegateSubjectRows list
}

/// What one commit of an append-by-run table did to its periods: the
/// entries it replaced and the entries it wrote. Walking these back from the
/// head gives the periods as they stood at an earlier commit — all an `AsOf`
/// read needs besides the run.
type internal DelegateCommitRecord = {
    /// The run the commit made current.
    Run: DelegateRun
    /// The entries the commit's slice replaced, as they stood before it.
    Replaced: FactTablePeriodEntry list
    /// The entries the commit wrote.
    Written: FactTablePeriodEntry list
    /// The sequence of the commit it was made over: the next record back.
    /// `None` in a record written before it was kept, whose next record back
    /// is the one below it.
    Base: int64 option
}

/// A run a block's rows name as their writer, with what it mints with: kept
/// in the block, so a read of the block reads no blob a run.
type internal DelegateBlockRun = {
    Run: DelegateRun
    /// The run's provenance, an imported run's cells narrowed to the block's
    /// subjects.
    Provenance: FactTableRunProvenance
    Inputs: string list
    Method: DeclaredMethod option
}

/// A copy of one range of a table's period index, as one committed root
/// names it: the range's current rows for one bucket of subjects, each naming
/// its writer, and those writers. Written by `DelegatedFactStore.Compact`,
/// never by a commit, under a name derived from the range's reference.
type internal DelegateBlock = {
    /// The range (`FactTableRangeRef.Key`).
    Key: int64
    /// The commit that wrote the range's part (`FactTableRangeRef.Generation`).
    Generation: int64
    /// The range's digest, as the root records it.
    RangeDigest: string
    /// The bucket of subjects the block holds.
    Bucket: int
    /// How many buckets the range's rows are split into.
    Buckets: int
    /// The runs the rows name as their writers.
    Runs: DelegateBlockRun list
    /// The rows, in canonical order.
    Rows: DelegateStoredRow list
}

/// What one call of `DelegatedFactStore.Compact` did in a scope.
type DelegateCompactionReport = {
    /// The delegated tables kept in a period index it walked.
    Tables: int
    /// The ranges it copied into blocks.
    Ranges: int
    /// The blocks it wrote.
    Written: int
    /// The blocks it removed, each copying a range no committed root names
    /// any more.
    Removed: int
    /// What it could not copy, each with why. The next call tries again.
    Skipped: string list
}

/// How a range's rows are split into blocks, and where each is kept.
[<RequireQualifiedAccess>]
module internal DelegateBlocks =

    /// About how many subjects one block holds.
    [<Literal>]
    let SubjectsPerBlock = 4

    /// How many buckets a range's rows are split into: about
    /// `SubjectsPerBlock` subjects each, from the rows a period of the range
    /// holds. Derived from the range's reference alone, so the call that
    /// writes the blocks and the read that finds them agree.
    let buckets (range: FactTableRangeRef) : int =
        if range.Count <= 0 then
            1
        else
            let perPeriod = (range.RowCount + range.Count - 1) / range.Count
            max 1 ((perPeriod + SubjectsPerBlock - 1) / SubjectsPerBlock)

    /// The bucket a subject's rows are in: a hash stable across processes.
    let bucketOf (buckets: int) (subject: string list) : int =
        if buckets <= 1 then
            0
        else
            let hash =
                Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(String.concat "\n" subject))

            int (BitConverter.ToUInt32(hash, 0) % uint32 buckets)

    /// Where a range's block for `bucket` sits under `prefix`.
    let name (prefix: string) (range: FactTableRangeRef) (bucket: int) : string =
        sprintf "%s%d/%020d-%d-of-%d.json" prefix range.Key range.Generation bucket (buckets range)

    /// The range and generation a block's name records.
    let parse (prefix: string) (name: string) : (int64 * int64) option =
        if not (name.StartsWith(prefix, StringComparison.Ordinal)) then
            None
        else
            match name.Substring(prefix.Length).Split('/') with
            | [| key; file |] ->
                match Int64.TryParse key, Int64.TryParse(file.Split('-').[0]) with
                | (true, key), (true, generation) -> Some(key, generation)
                | _ -> None
            | _ -> None

    /// Whether a block is the one `range`'s reference names for `bucket`.
    let copies (range: FactTableRangeRef) (bucket: int) (block: DelegateBlock) : bool =
        block.Key = range.Key
        && block.Generation = range.Generation
        && block.RangeDigest = range.RangeDigest
        && block.Bucket = bucket
        && block.Buckets = buckets range

    /// A run's provenance for a block holding `subjects`: an imported run's
    /// cells narrowed to them, which leaves what `FactTableRunProvenance.rewrite`
    /// makes of each of their rows as it was.
    let narrow (subjects: Set<string list>) (provenance: FactTableRunProvenance) : FactTableRunProvenance =
        match provenance with
        | ComputedRun -> ComputedRun
        | ImportedRun origins ->
            origins
            |> List.map (fun o -> {
                o with
                    Cells = o.Cells |> List.filter (fun c -> subjects.Contains c.Subject)
            })
            |> ImportedRun

/// What the end of a run owes the runs that ended before it: those whose
/// leftovers a refused delete left at rest, or whose record could not be
/// read. It grows with what the store refused, never with the runs the scope
/// committed, and its presence says the scope's leftovers from before it was
/// kept have been walked.
type internal DelegateSweepRecord = {
    /// The ended runs a later end retries.
    Owed: string list
}

/// The sequence a commit of a table is writing under, taken before it writes
/// anything there: on a store with conditional writes, one commit at a time
/// holds a sequence, and no sequence is ever taken twice, so two attempts
/// never write or delete under the same names.
type internal DelegateCommitIntent = {
    /// The run committing.
    Run: string
    /// The sequence its blobs are written under.
    Sequence: int64
    /// Its commit is known not to have moved the head, and what it wrote
    /// under the sequence is deleted: the sequence is burned, and the next
    /// commit takes the one after it.
    Released: bool
    /// Unique to each write, so every write of the intent mints a new etag
    /// on a store that mints etags from the content.
    Nonce: string
    /// A refresh of the fact tier was missed: the next commit to land
    /// refreshes every period, not only its slice.
    Missed: bool
}

/// Which call of a run may write its table's head, or that the run has
/// ended, so no call of it writes the head again. Written only by
/// conditional writes and never deleted. Every write carries the writing
/// call and a count, so its bytes, and its etag, are new each time.
type internal DelegateRunFence = {
    /// The call that wrote it.
    Call: string
    /// How many times that call has written it.
    Count: int
    /// The sequence a commit call holds while it may write the head.
    Committing: int64 option
    /// The run's end, once proved: `Rejected` or `Abandoned`.
    Ended: string option
    /// Why it ended.
    Reason: string option
}

/// A committed state of a table kept in a period index: the index of a later
/// head, and the commits between them undone.
type internal DelegateIndexedImage = {
    /// The root of the index.
    Root: string
    /// The content digest the head that names the root commits it to.
    Digest: string
    /// The records of the commits since the state's, newest first: undone in
    /// that order over the index's periods.
    Undone: DelegateCommitRecord list
}

/// Where the rows of a committed state of a delegated table are kept.
[<RequireQualifiedAccess>]
type internal DelegateImage =
    /// One whole image, the commit's own (a table stored before rows were
    /// kept by period).
    | Whole
    /// By period: the entries as they stood at the commit (a head of the
    /// release before the period index).
    | Periods of FactTablePeriodEntry list
    /// By period, in a period index: read by range.
    | Indexed of DelegateIndexedImage

/// A committed state of a delegated table: the run that made it, and where
/// its rows are kept.
type internal DelegateTableState = {
    Run: DelegateRun
    Image: DelegateImage
}

/// What a committed run mints its rows with: the provenance it was opened
/// with, and the inputs and method it
/// declared.
type internal DelegateRunMinting = {
    Provenance: FactTableRunProvenance
    Inputs: string list
    Method: DeclaredMethod option
}

/// A row a table read returns, with the run that wrote it and what that run
/// mints its rows with — so a row carried forward by a later run is minted
/// under its own run.
type internal DelegateMintedRow = {
    /// The row, as the read asked for it.
    Row: DelegateTableRow
    /// The run that wrote the row.
    Run: DelegateRun
    /// What that run mints its rows with.
    Minting: DelegateRunMinting
}

/// An answer to a `DelegateTableRead`.
[<RequireQualifiedAccess>]
type internal DelegateTableAnswer =
    | Rows of DelegateMintedRow list
    | Ranked of ranked: DelegateMintedRow list * stats: PopulationStats * truncated: bool
    | Totals of DelegateChildTotal list

/// What a delegate mints a draft for.
type internal DelegateMintSource =
    /// A row of the run.
    | MintedRow of DelegateTableRow
    /// A quoted fact whose row the run no longer carries.
    | RemovedQuote of Fact

/// Minting — how a table row becomes an ordinary fact. Shared by the
/// decorator, the ranking tiebreak and the refresh walk, so the id a row
/// is ranked by is the id it is minted under.
module DelegateMint =

    /// The period a delegate's record fact spans: fixed, so every refresh
    /// of one delegate lands in ONE lineage and supersedes the last.
    let RecordPeriod: TemporalExtent = {
        From = Instant.ofDateTime (DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        To = Instant.ofDateTime (DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc))
        Label = Some "delegate"
    }

    /// The trigger reference a minted fact carries — the run that produced
    /// its row, in the default writer's form.
    let triggerRef (tableId: string) (runId: string) : string =
        sprintf "fact-table-run:%s/%s" tableId runId

    /// The draft a row mints before its run's provenance and declared method
    /// are applied: the delegate's metric, method and class; the row's
    /// subject, period and value; the run's watermark as the result
    /// reference and among the input hashes. For an append-by-run table this
    /// is exactly the fact the default writer would have written.
    let private rowDraft (delegateFact: DelegateFact) (run: DelegateRun) (row: DelegateTableRow) : FactDraft =
        let token = DelegateFact.token run.Watermark

        {
            Subject = {
                Hierarchy = delegateFact.Query.Hierarchy
                Path = row.Subject
            }
            Metric = delegateFact.Metric
            Value = row.Value
            Period = row.Period
            Method = delegateFact.Method
            Evidence = {
                ResultRef = Some token
                InputHashes = [ Fact.valueHash row.Value; token ]
                TriggerRef = Some(triggerRef run.TableId run.RunId)
            }
            Confidence = None
            Disclosure = delegateFact.Disclosure
        }

    /// The stamp a run's declared inputs and method imply — the default
    /// writer's own rewrite, so a row reads the same through either writer.
    /// Identity when the run declared neither.
    let private stamp (minting: DelegateRunMinting) : FactDraft -> FactDraft =
        FactTableRunOptions.rewrite {
            FactTableRunOptions.none with
                Inputs = minting.Inputs
                Method = minting.Method
        }

    /// The one draft a delegate mints, for a row its run carries or for the
    /// absence that supersedes a quoted fact whose row the run no longer
    /// carries. Rewritten as the run's provenance says (identical for a
    /// computed run) and stamped with its declared inputs and method. A removal is
    /// always in the QUOTED fact's own lineage, naming an origin's withdrawal
    /// where the provenance records one, so it supersedes that fact whichever
    /// lineage the run would have minted the row into.
    let internal draft
        (minting: DelegateRunMinting)
        (delegateFact: DelegateFact)
        (run: DelegateRun)
        (source: DelegateMintSource)
        : FactDraft =
        let rewrite = FactTableRunProvenance.rewrite minting.Provenance

        match source with
        | MintedRow row -> rowDraft delegateFact run row |> rewrite
        | RemovedQuote fact ->
            let removal =
                rowDraft delegateFact run {
                    Subject = fact.Subject.Path
                    Period = fact.Period
                    Value = Absent(sprintf "removed by fact-table run %s" (DelegateFact.token run.Watermark))
                }
                |> rewrite

            if Fact.methodIdentity removal.Method = Fact.methodIdentity fact.Method then
                removal
            else
                { removal with Method = fact.Method }
        |> stamp minting

    /// The delegate's record: one fact per delegate, at the hierarchy root,
    /// whose value points at the run (`Series` of the watermark token). A
    /// refresh re-asserts it, and it supersedes the last one.
    let recordDraft (delegateFact: DelegateFact) (run: DelegateRun) : FactDraft =
        let token = DelegateFact.token run.Watermark

        {
            Subject = {
                Hierarchy = delegateFact.Query.Hierarchy
                Path = []
            }
            Metric = delegateFact.Metric
            Value = Series(HostKey token, None)
            Period = RecordPeriod
            Method = delegateFact.Method
            Evidence = {
                ResultRef = Some token
                InputHashes = [ token ]
                TriggerRef = Some(triggerRef run.TableId run.RunId)
            }
            Confidence = None
            Disclosure = delegateFact.Disclosure
        }

    /// A draft as the fact it would be, recorded at `asOf` — how a quote
    /// from a run that is no longer current is reconstructed. The write
    /// plan's own draft-to-fact step (`FactWrite.recordedAt`),
    /// so a quote is addressed exactly as a write of the same draft is.
    let reconstruct (draft: FactDraft) (asOf: DateTime) : Fact = FactWrite.recordedAt draft asOf

    /// The id a draft is minted under: its content address, computed as a
    /// write of it is addressed (`FactWrite.address`), without the fact.
    let internal idOf (draft: FactDraft) : string =
        Fact.compute
            draft.Subject
            draft.Metric
            draft.Period
            draft.Method
            (Fact.effectiveInputHashes draft.Method draft.Evidence draft.Value)

    /// A row of the current table as a head: the row
    /// (`FactSurfaceRow.ofFact`) of the fact a quote of it mints, at its
    /// run's commit, built without the fact.
    let internal surfaceRow (delegateFact: DelegateFact) (minted: DelegateMintedRow) : FactSurfaceRow =
        let draft = draft minted.Minting delegateFact minted.Run (MintedRow minted.Row)

        {
            Member = {
                FactId = idOf draft
                Subject = draft.Subject
                Magnitude = PopulationValue.comparable draft.Value
                PeriodFrom = Instant.toDateTime draft.Period.From
                PeriodTo = Instant.toDateTime draft.Period.To
                AsOf = Instant.toDateTime (Instant.ofDateTime minted.Run.Watermark.CommittedAt)
                MethodIdentity = Fact.methodIdentity draft.Method
            }
            Disclosure = Disclosure.toString draft.Disclosure
            Label = draft.Period.Label
            Value = draft.Value
        }

/// Resolution of the composition's delegated tables into delegate records.
module DelegateFacts =

    /// The delegate records for the named tables — one per column — or an
    /// `Error` naming the first table that cannot be delegated (undeclared,
    /// its hierarchy unregistered, or its level not one of the hierarchy's).
    let resolve
        (tables: IFactTableRegistry)
        (registry: IMetricRegistry option)
        (tableIds: string list)
        : Result<DelegateFact list, string> =
        let one (tableId: string) =
            match tables.TryGetTable tableId with
            | None -> Error(sprintf "delegate fact: table '%s' is not declared by any module" tableId)
            | Some table ->
                match registry |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy) with
                | None ->
                    Error(
                        sprintf
                            "delegate fact: table '%s' names hierarchy '%s', which no module registers"
                            tableId
                            table.Hierarchy
                    )
                | Some hierarchy -> DelegateFact.ofTable hierarchy table

        tableIds
        |> List.distinct
        |> List.fold
            (fun acc tableId ->
                match acc, one tableId with
                | Error e, _ -> Error e
                | Ok _, Error e -> Error e
                | Ok xs, Ok ys -> Ok(xs @ ys))
            (Ok [])

/// Reads and writes of one blob guarded by its etag, on a store with
/// conditional writes, so a write over a blob as it was read is refused when
/// another write came between them. On a store without them the same calls
/// are a plain read and a plain write.
module internal DelegateTagged =

    /// The condition a write over a blob as it was read carries: `None` on a
    /// store without conditional writes.
    type Read<'T> = {
        Value: 'T option
        Over: ETagCondition option
    }

    /// What a guarded write did.
    type Written =
        /// Written; a write over it as written carries `Over`.
        | Landed of Over: ETagCondition option
        /// Another write came between the read and this one; nothing written.
        | Moved

    let private encode (value: 'T) =
        Text.Encoding.UTF8.GetBytes(FactTableBlobIo.serialize value)

    /// The blob and the condition a write over it carries. One round trip for
    /// a blob that is there; a failed download is told from a missing blob by
    /// one existence check and one more download, as `FactTableBlobIo.tryGet`
    /// tells them apart.
    let tryGet<'T>
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        : Async<Result<Read<'T>, FactTableWriteError>> =
        match storage with
        | :? IConditionalBlobStorage as cas ->
            let found (bytes: byte[], etag: string) =
                FactTableBlobIo.deserialize<'T> name bytes
                |> Result.map (fun value -> {
                    Value = Some value
                    Over = Some(IfMatch etag)
                })

            async {
                match! cas.DownloadWithETag(scopeId, name) with
                | Ok read -> return found read
                | Error _ ->
                    let! exists = storage.Exists(scopeId, name)

                    if exists then
                        match! cas.DownloadWithETag(scopeId, name) with
                        | Ok read -> return found read
                        | Error e -> return Error(FactTableStorageFailure(sprintf "read of '%s' failed: %s" name e))
                    else
                        return Ok { Value = None; Over = Some IfAbsent }
            }
        | _ -> async {
            match! FactTableBlobIo.tryGet<'T> storage scopeId name with
            | Ok value -> return Ok { Value = value; Over = None }
            | Error e -> return Error e
          }

    /// Write `value` over the blob as it was read (`over`), or plainly.
    let put
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (value: 'T)
        (over: ETagCondition option)
        : Async<Result<Written, FactTableWriteError>> =
        async {
            match storage, over with
            | (:? IConditionalBlobStorage as cas), Some condition ->
                match! cas.UploadWithETag(scopeId, name, encode value, condition) with
                | Ok etag -> return Ok(Landed(Some(IfMatch etag)))
                | Error(ETagMismatch _) -> return Ok Moved
                | Error(ConditionalWriteFailure e) ->
                    return Error(FactTableStorageFailure(sprintf "write of '%s' failed: %s" name e))
            | _ ->
                match! FactTableBlobIo.put storage scopeId name value with
                | Ok() -> return Ok(Landed None)
                | Error e -> return Error e
        }

    /// Attempts a read-modify-write makes before it reports the blob moving.
    [<Literal>]
    let Attempts = 4

    /// Change and write back one blob from `read`, read again and changed
    /// again when another write came between: `change` answers the value to
    /// write, or `None` when nothing need be written.
    let updateFrom
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (change: 'T option -> 'T option)
        (read: Read<'T>)
        : Async<Result<unit, FactTableWriteError>> =
        let rec attempt (remaining: int) (read: Read<'T>) = async {
            match change read.Value with
            | None -> return Ok()
            | Some value ->
                match! put storage scopeId name value read.Over with
                | Error e -> return Error e
                | Ok(Landed _) -> return Ok()
                | Ok Moved when remaining > 1 ->
                    match! tryGet<'T> storage scopeId name with
                    | Error e -> return Error e
                    | Ok again -> return! attempt (remaining - 1) again
                | Ok Moved -> return Error(FactTableStorageFailure(sprintf "'%s' kept moving" name))
        }

        attempt Attempts read

    /// Read, change and write back one blob, as `updateFrom`.
    let update
        (storage: IBlobStorage)
        (scopeId: string)
        (name: string)
        (change: 'T option -> 'T option)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match! tryGet<'T> storage scopeId name with
            | Error e -> return Error e
            | Ok read -> return! updateFrom storage scopeId name change read
        }

/// The table storage — rows kept by period, and the head that names them;
/// or, for a table stored before, row images per committed run. Internal:
/// the only doors onto it are the writer and the decorator, and the only
/// questions it answers are `DelegateTableRead`s.
type internal DelegateTableStore(storage: IBlobStorage) =

    let root = "_delegate-tables/"

    // Parsed row images of tables stored before rows were kept by period,
    // keyed by the run's identity AND its content digest — immutable once
    // committed, so a cache entry can never go stale. A handful of entries:
    // the current run of each hot table. Every cache
    // here is a `BoundedMemoIndex`, so at the cap the oldest entry goes and
    // the rest stay — a ninth table never empties the other eight.
    let CacheCap = 8

    let cache =
        BoundedMemoIndex<string * string * int64 * string, DelegateStoredRow array>(CacheCap, ignore)

    // A committed run's provenance, and the imported lineages as of a
    // committed run — keyed as the rows are, and immutable under that key
    // for the same reason.
    let provenanceCache =
        BoundedMemoIndex<string * string * int64 * string, FactTableRunProvenance>(CacheCap, ignore)

    let lineageCache =
        BoundedMemoIndex<string * string * int64 * string, string list>(CacheCap, ignore)

    let optionsCache =
        BoundedMemoIndex<string * string * int64 * string, FactTableRunOptions>(CacheCap, ignore)

    // Chunks of tables kept by period, by name: a read of one period reads
    // one, so more are held than whole images were.
    let chunkCache =
        BoundedMemoIndex<string * string * string, DelegateChunk>(8 * CacheCap, ignore)

    // The roots and parts of period indexes, by name and the digest they were
    // checked against: each is written once under its name, so a cached one
    // never goes stale.
    let rootCache =
        BoundedMemoIndex<string * string * string, FactTableIndexRoot>(CacheCap, ignore)

    let partCache =
        BoundedMemoIndex<string * string * string, FactTablePeriodEntry list>(8 * CacheCap, ignore)

    // Blocks, by name: a name carries the range's generation, so a cached
    // block never goes stale. A year meets at most seven ranges, so this holds
    // a year's series of two subjects; a block is at most a few hundred rows.
    let blockCache =
        BoundedMemoIndex<string * string, DelegateBlock>(2 * CacheCap, ignore)

    let indexPrefix (tableId: string) = sprintf "%sindex/%s/" root tableId

    // A commit undone: the entries it wrote go, the entries it replaced
    // return.
    let undo (entries: FactTablePeriodEntry list) (record: DelegateCommitRecord) =
        let written = record.Written |> List.map (fun e -> e.From, e.To) |> Set.ofList

        entries
        |> List.filter (fun e -> not (written.Contains(e.From, e.To)))
        |> List.append record.Replaced
        |> List.sortBy (fun e -> e.From, e.To)

    // Where a head keeps the table's periods.
    let imageOf (head: DelegatePeriodHead) : Result<DelegateImage, FactTableWriteError> =
        match head.Index, head.Periods with
        | Some index, _ ->
            Ok(
                DelegateImage.Indexed {
                    Root = index
                    Digest = head.Current.Run.Watermark.ContentDigest
                    Undone = []
                }
            )
        | None, Some periods -> Ok(DelegateImage.Periods periods)
        | None, None ->
            Error(
                FactTableStorageFailure(
                    sprintf "the head of table '%s' names neither periods nor a period index" head.Current.Run.TableId
                )
            )

    /// The layout's root, under which the latest-run pointers sit.
    member _.Root = root
    member _.RecordName(runId: string) = sprintf "%sruns/%s.json" root runId
    member _.RecordsPrefix = sprintf "%sruns/" root
    member _.StagedPrefix(runId: string) = sprintf "%sstaged/%s/" root runId
    member _.StagedRoot = sprintf "%sstaged/" root

    member this.StagedName (runId: string) (offset: int) =
        sprintf "%s%010d.json" (this.StagedPrefix runId) offset

    member _.HeadName(tableId: string) = sprintf "%shead/%s.json" root tableId
    /// The claim a table's open run holds.
    member _.ClaimName(tableId: string) = sprintf "%sopen/%s.json" root tableId
    member _.HeadsPrefix = sprintf "%shead/" root

    /// Where the heads of tables kept by period sit.
    member _.PeriodHeadsPrefix = sprintf "%sheads/" root

    member _.RowsName (tableId: string) (sequence: int64) =
        sprintf "%srows/%s/%020d.json" root tableId sequence

    member _.RowsPrefix(tableId: string) = sprintf "%srows/%s/" root tableId

    /// Where the head of a table kept by period sits.
    member _.PeriodHeadName(tableId: string) = sprintf "%sheads/%s.json" root tableId

    /// Where a chunk of a table kept by period sits.
    member _.ChunkName (tableId: string) (chunk: string) =
        sprintf "%schunks/%s/%s.json" root tableId chunk

    /// Where the period index of a table kept by period sits.
    member _.IndexPrefix(tableId: string) = indexPrefix tableId

    /// The prefix of every chunk the commit at `sequence` writes
    /// (`FactTablePeriodLayout.chunk` names them `<sequence>-<n>`).
    member _.ChunksAt (tableId: string) (sequence: int64) =
        sprintf "%schunks/%s/%d-" root tableId sequence

    /// The prefix of every index part the commit at `sequence` writes
    /// (`FactTablePeriodIndex.partName`).
    member _.PartsAt (tableId: string) (sequence: int64) =
        sprintf "%s%020d/" (indexPrefix tableId) sequence

    /// Where the blocks of a table kept in a period index sit.
    member _.BlocksPrefix(tableId: string) = sprintf "%sblocks/%s/" root tableId

    /// Where an earlier release marks that a commit's refresh of the fact
    /// tier failed. This release keeps the mark in the commit intent, and
    /// reads this one only when the table has no intent.
    member _.RefreshName(tableId: string) =
        sprintf "%srefresh/%s.json" root tableId

    /// Where the subject tally of a table kept by period sits.
    member _.TallyName(tableId: string) =
        sprintf "%stallies/%s.json" root tableId

    /// Where the commit records of an append-by-run table kept by period sit.
    member _.CommitsPrefix(tableId: string) = sprintf "%scommits/%s/" root tableId

    /// A commit record's name, by its sequence: a commit retried at a
    /// sequence a failed one used writes over what that one left.
    member this.CommitName (tableId: string) (sequence: int64) =
        sprintf "%s%020d.json" (this.CommitsPrefix tableId) sequence

    member _.QuoteName(factId: string) = sprintf "%squotes/%s.json" root factId

    /// Where a run's provenance is kept — only for an imported
    /// run; a computed run keeps nothing.
    member _.ProvenanceName(runId: string) =
        sprintf "%sprovenance/%s.json" root runId

    member _.ProvenanceRoot = sprintf "%sprovenance/" root

    /// Where a run's declared method is kept — only for a run
    /// that declared one.
    member _.MethodName(runId: string) = sprintf "%smethods/%s.json" root runId

    member _.MethodRoot = sprintf "%smethods/" root

    /// Where the certificates a table's runs imported under are recorded.
    member _.LineagesName(tableId: string) =
        sprintf "%slineages/%s.json" root tableId

    /// Where the sequence a commit of the table is writing under is held.
    member _.IntentName(tableId: string) =
        sprintf "%scommitting/%s.json" root tableId

    /// Where the run's fence is kept: which call may write the head.
    member _.FenceName(runId: string) = sprintf "%sfences/%s.json" root runId

    member _.Storage = storage

    /// The head of a table stored before rows were kept by period.
    member this.Head(scopeId: string, tableId: string) : Async<Result<DelegateTableHead option, string>> = async {
        match! FactTableBlobIo.tryGet<DelegateTableHead> storage scopeId (this.HeadName tableId) with
        | Ok head -> return Ok head
        | Error e -> return Error(FactTableWriteError.describe e)
    }

    /// The head of a table kept by period; `None` for a table that never
    /// committed, or one stored before rows were kept by period.
    member this.PeriodHead
        (scopeId: string, tableId: string)
        : Async<Result<DelegatePeriodHead option, FactTableWriteError>> =
        FactTableBlobIo.tryGet<DelegatePeriodHead> storage scopeId (this.PeriodHeadName tableId)

    /// The table's current state, from its head: kept by period, or the last
    /// commit of a head stored before rows were.
    member this.State
        (scopeId: string, tableId: string)
        : Async<Result<DelegateTableState option, FactTableWriteError>> =
        async {
            match! this.PeriodHead(scopeId, tableId) with
            | Error e -> return Error e
            | Ok head -> return! this.StateOf(scopeId, tableId, head)
        }

    /// The state a head read names: kept by period, or, with no head kept by
    /// period, the last commit of a head stored before rows were.
    member this.StateOf
        (scopeId: string, tableId: string, head: DelegatePeriodHead option)
        : Async<Result<DelegateTableState option, FactTableWriteError>> =
        async {
            match head with
            | Some head ->
                return
                    imageOf head
                    |> Result.map (fun image ->
                        Some {
                            Run = head.Current.Run
                            Image = image
                        })
            | None ->
                match! FactTableBlobIo.tryGet<DelegateTableHead> storage scopeId (this.HeadName tableId) with
                | Error e -> return Error e
                | Ok head ->
                    return
                        Ok(
                            head
                            |> Option.bind (fun h -> List.tryLast h.Commits)
                            |> Option.map (fun c -> {
                                Run = c.Run
                                Image = DelegateImage.Whole
                            })
                        )
        }

    /// The head a commit is made over, the state it names, and the condition
    /// the commit's head write carries: written only over the head this
    /// read, on a store with conditional writes.
    member this.CommitBase
        (scopeId: string, tableId: string)
        : Async<
              Result<DelegatePeriodHead option * DelegateTableState option * ETagCondition option, FactTableWriteError>
           >
        =
        async {
            match! DelegateTagged.tryGet<DelegatePeriodHead> storage scopeId (this.PeriodHeadName tableId) with
            | Error e -> return Error e
            | Ok head ->
                match! this.StateOf(scopeId, tableId, head.Value) with
                | Error e -> return Error e
                | Ok state -> return Ok(head.Value, state, head.Over)
        }

    /// The table's current commit, whole: what its standing reports.
    member this.Committed
        (scopeId: string, tableId: string)
        : Async<Result<DelegateTableCommit option, FactTableWriteError>> =
        async {
            match! this.PeriodHead(scopeId, tableId) with
            | Error e -> return Error e
            | Ok(Some head) -> return Ok(Some head.Current)
            | Ok None ->
                match! FactTableBlobIo.tryGet<DelegateTableHead> storage scopeId (this.HeadName tableId) with
                | Error e -> return Error e
                | Ok head -> return Ok(head |> Option.bind (fun h -> List.tryLast h.Commits))
        }

    /// The state current now.
    member this.Current(scopeId: string, tableId: string) : Async<Result<DelegateTableState option, string>> = async {
        match! this.State(scopeId, tableId) with
        | Ok state -> return Ok state
        | Error e -> return Error(FactTableWriteError.describe e)
    }

    /// The state that was current at `asOf`: the latest commit at or before
    /// it, with the periods as they stood then. A table kept by period is
    /// walked back from its head through the record of each later commit; a
    /// time before its first such commit is answered from the head it was
    /// carried over from, if any.
    member this.At
        (scopeId: string, tableId: string, asOf: DateTime)
        : Async<Result<DelegateTableState option, string>> =
        async {
            let t = asOf.ToUniversalTime()

            let before () = async {
                match! this.Head(scopeId, tableId) with
                | Error e -> return Error e
                | Ok head ->
                    return
                        Ok(
                            head
                            |> Option.bind (fun h ->
                                h.Commits
                                |> List.filter (fun c -> c.Run.Watermark.CommittedAt <= t)
                                |> List.tryLast)
                            |> Option.map (fun c -> {
                                Run = c.Run
                                Image = DelegateImage.Whole
                            })
                        )
            }

            let record (name: string) = async {
                match! FactTableBlobIo.tryGet<DelegateCommitRecord> storage scopeId name with
                | Ok(Some record) -> return Ok record
                | Ok None -> return Error(sprintf "the commit record '%s' is missing" name)
                | Error e -> return Error(FactTableWriteError.describe e)
            }

            match! this.PeriodHead(scopeId, tableId) with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok None -> return! before ()
            | Ok(Some head) ->
                match imageOf head with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok image when head.Current.Run.Watermark.CommittedAt <= t ->
                    return
                        Ok(
                            Some {
                                Run = head.Current.Run
                                Image = image
                            }
                        )
                | Ok image ->
                    let prefix = this.CommitsPrefix tableId
                    let! names = storage.List(scopeId, prefix)

                    // Newest first, and none past the head: a record a failed commit
                    // left is written over by the commit that takes its sequence.
                    let logged =
                        names
                        |> List.choose (fun name ->
                            match Int64.TryParse(name.Substring(prefix.Length).Replace(".json", "")) with
                            | true, sequence when sequence <= head.Current.Run.Watermark.Sequence ->
                                Some(sequence, name)
                            | _ -> None)
                        |> List.sortByDescending fst

                    // Each later commit undone, newest first, until the one current
                    // at `t`. Periods held in an index are undone as they are read.
                    // A record names the commit it was made over, so a record left
                    // under a sequence no commit landed at is passed over.
                    let rec walk (remaining: (int64 * string) list) (image: DelegateImage) = async {
                        match remaining with
                        | [] -> return! before ()
                        | (sequence, name) :: rest ->
                            match! record name with
                            | Error e -> return Error e
                            | Ok r when r.Run.Watermark.CommittedAt <= t ->
                                return Ok(Some { Run = r.Run; Image = image })
                            | Ok r ->
                                let undone =
                                    match image with
                                    | DelegateImage.Periods entries -> DelegateImage.Periods(undo entries r)
                                    | DelegateImage.Indexed indexed ->
                                        DelegateImage.Indexed {
                                            indexed with
                                                Undone = indexed.Undone @ [ r ]
                                        }
                                    | DelegateImage.Whole -> DelegateImage.Whole

                                let below = r.Base |> Option.defaultValue (sequence - 1L)
                                return! walk (rest |> List.filter (fun (s, _) -> s <= below)) undone
                    }

                    return! walk logged image
        }

    /// The stored image at `sequence` of a table stored before rows were
    /// kept by period, read from storage rather than the cache: what a commit
    /// carries over and what the attribution task rewrites, so neither ever
    /// acts on an image read before an attribution was recorded. `None` when
    /// no image is stored there.
    member this.StoredImage
        (scopeId: string, tableId: string, sequence: int64)
        : Async<Result<DelegateStoredRow list option, FactTableWriteError>> =
        FactTableBlobIo.tryGet<DelegateStoredRow list> storage scopeId (this.RowsName tableId sequence)

    /// The whole image of a run of a table stored before rows were kept by
    /// period.
    member this.Rows(scopeId: string, run: DelegateRun) : Async<Result<DelegateStoredRow array, string>> = async {
        let key = scopeId, run.TableId, run.Watermark.Sequence, run.Watermark.ContentDigest

        match cache.TryGet key with
        | Some rows -> return Ok rows
        | None ->
            match! this.StoredImage(scopeId, run.TableId, run.Watermark.Sequence) with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok None -> return Error(sprintf "the rows of run %s are missing" (DelegateFact.token run.Watermark))
            | Ok(Some rows) ->
                let image = List.toArray rows
                cache.Set(key, image)
                return Ok image
    }

    /// A chunk of a table kept by period. A chunk is written once under its
    /// name and never rewritten, so a cached one never goes stale.
    member this.Chunk(scopeId: string, tableId: string, chunk: string) : Async<Result<DelegateChunk, string>> = async {
        let key = scopeId, tableId, chunk

        match chunkCache.TryGet key with
        | Some held -> return Ok held
        | None ->
            match! FactTableBlobIo.tryGet<DelegateChunk> storage scopeId (this.ChunkName tableId chunk) with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok None -> return Error(sprintf "chunk '%s' of table '%s' is missing" chunk tableId)
            | Ok(Some held) ->
                chunkCache.Set(key, held)
                return Ok held
    }

    /// The root of a table's period index, checked against the digest its
    /// head commits to.
    member _.IndexRoot
        (scopeId: string, tableId: string, name: string, digest: string)
        : Async<Result<FactTableIndexRoot, FactTableWriteError>> =
        async {
            let key = scopeId, name, digest

            match rootCache.TryGet key with
            | Some held -> return Ok held
            | None ->
                match! FactTablePeriodIndex.readRoot storage scopeId tableId name digest with
                | Error e -> return Error e
                | Ok held ->
                    rootCache.Set(key, held)
                    return Ok held
        }

    /// One range's periods, checked against the root's reference.
    member _.IndexPart
        (scopeId: string, tableId: string, range: FactTableRangeRef)
        : Async<Result<FactTablePeriodEntry list, FactTableWriteError>> =
        async {
            let key =
                scopeId, FactTablePeriodIndex.partOf (indexPrefix tableId) range, range.RangeDigest

            match partCache.TryGet key with
            | Some held -> return Ok held
            | None ->
                match! FactTablePeriodIndex.readPart storage scopeId (indexPrefix tableId) range with
                | Error e -> return Error e
                | Ok held ->
                    partCache.Set(key, held)
                    return Ok held
        }

    /// What a commit over the indexed state `image` builds from: its root,
    /// and the periods of the ranges its slice and its periods' starts meet.
    member this.IndexHeld
        (
            scopeId: string,
            tableId: string,
            image: DelegateIndexedImage,
            slice: TemporalExtent option,
            starts: DateTime list
        ) : Async<Result<FactTableIndexHeld, FactTableWriteError>> =
        async {
            match! this.IndexRoot(scopeId, tableId, image.Root, image.Digest) with
            | Error e -> return Error e
            | Ok held ->
                let ranges = FactTablePeriodIndex.touched held slice starts

                match! FactTablePeriodIndex.readParts (fun r -> this.IndexPart(scopeId, tableId, r)) ranges with
                | Error e -> return Error e
                | Ok entries ->
                    return
                        Ok {
                            Entries = entries
                            Touched = ranges |> List.map _.Key |> Set.ofList
                            Root = Some(image.Root, held)
                        }
        }

    /// The periods of an indexed state that overlap `periods` (every period
    /// for `None`): the ranges they meet read, and the later commits undone.
    member this.IndexedEntries
        (scopeId: string, tableId: string, image: DelegateIndexedImage, periods: TemporalExtent option)
        : Async<Result<FactTablePeriodEntry list, FactTableWriteError>> =
        async {
            match! this.IndexRoot(scopeId, tableId, image.Root, image.Digest) with
            | Error e -> return Error e
            | Ok held ->
                return!
                    this.RangeEntries(
                        scopeId,
                        tableId,
                        held.Ranges
                        |> List.filter (fun r -> FactTablePeriodIndex.meets periods r.Earliest r.Latest),
                        image.Undone,
                        periods
                    )
        }

    /// The periods of `ranges` that overlap `periods` (every period for
    /// `None`), the commits `undone` undone.
    member this.RangeEntries
        (
            scopeId: string,
            tableId: string,
            ranges: FactTableRangeRef list,
            undone: DelegateCommitRecord list,
            periods: TemporalExtent option
        ) : Async<Result<FactTablePeriodEntry list, FactTableWriteError>> =
        async {
            match! FactTablePeriodIndex.readParts (fun r -> this.IndexPart(scopeId, tableId, r)) ranges with
            | Error e -> return Error e
            | Ok entries ->
                return
                    Ok(
                        undone
                        |> List.fold undo entries
                        |> List.filter (fun e ->
                            periods
                            |> Option.forall (fun p ->
                                Instant.ofDateTime e.From < p.To && p.From < Instant.ofDateTime e.To))
                    )
        }

    /// The block `range`'s reference names for `bucket`; `None` when there is
    /// none, or what is there copies another state of the range.
    member this.Block
        (scopeId: string, tableId: string, range: FactTableRangeRef, bucket: int)
        : Async<Result<DelegateBlock option, string>> =
        async {
            let name = DelegateBlocks.name (this.BlocksPrefix tableId) range bucket

            match blockCache.TryGet((scopeId, name)) with
            | Some held -> return Ok(Some held)
            | None ->
                match! FactTableBlobIo.tryGet<DelegateBlock> storage scopeId name with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok(Some held) when DelegateBlocks.copies range bucket held ->
                    blockCache.Set((scopeId, name), held)
                    return Ok(Some held)
                | Ok _ -> return Ok None
        }

    /// Keep what a commit wrote of its index, so the reads after it do not
    /// fetch it again.
    member _.Remember(scopeId: string, index: FactTableIndexWrite) =
        rootCache.Set((scopeId, index.RootName, index.Digest), index.Root)

        for name, part in index.Parts do
            match index.Root.Ranges |> List.tryFind (fun r -> r.Key = part.Key) with
            | Some range -> partCache.Set((scopeId, name, range.RangeDigest), part.Entries)
            | None -> ()

    /// The rows the periods of `entries` hold, each chunk read once, in
    /// canonical order, each with the run that wrote it.
    member this.PeriodRows
        (scopeId: string, tableId: string, entries: FactTablePeriodEntry list)
        : Async<Result<(DelegateStoredRow * DelegateRun) array, string>> =
        async {
            let rec read (remaining: (string * FactTablePeriodEntry list) list) acc = async {
                match remaining with
                | [] -> return Ok(List.rev acc |> Array.concat)
                | (chunk, named: FactTablePeriodEntry list) :: rest ->
                    match! this.Chunk(scopeId, tableId, chunk) with
                    | Error e -> return Error e
                    | Ok held ->
                        let wanted = named |> List.map (fun e -> e.From, e.To) |> Set.ofList
                        let runs = held.Runs |> List.map (fun r -> r.RunId, r) |> Map.ofList

                        let rows =
                            held.Rows
                            |> List.filter (DelegateStoredRow.period >> wanted.Contains)
                            |> List.map (fun row ->
                                match row.WrittenBy |> Option.bind runs.TryFind with
                                | Some run -> Ok(row, run)
                                | None ->
                                    Error(
                                        sprintf
                                            "a row of chunk '%s' of table '%s' names no writer the chunk records"
                                            chunk
                                            tableId
                                    ))

                        match
                            rows
                            |> List.tryPick (function
                                | Error e -> Some e
                                | Ok _ -> None)
                        with
                        | Some e -> return Error e
                        | None -> return! read rest ((rows |> List.choose Result.toOption |> List.toArray) :: acc)
            }

            match! read (entries |> List.groupBy _.Chunk) [] with
            | Error e -> return Error e
            | Ok rows -> return Ok(rows |> Array.sortBy (fun (r, _) -> r.Subject, r.Period.From, r.Period.To))
        }

    /// The rows of a committed state whose periods overlap `periods` (every
    /// row for `None`), in canonical order, each with the run that wrote it.
    /// A row of a whole image with no writer was written by the image's own
    /// run; a row naming a run the table's head does not record is a fault.
    member this.Written
        (scopeId: string, state: DelegateTableState, periods: TemporalExtent option)
        : Async<Result<(DelegateStoredRow * DelegateRun) array, string>> =
        async {
            let image = state.Run

            match state.Image with
            | DelegateImage.Periods entries ->
                let overlapping =
                    entries
                    |> List.filter (fun e ->
                        periods
                        |> Option.forall (fun p ->
                            Instant.ofDateTime e.From < p.To && p.From < Instant.ofDateTime e.To))

                return! this.PeriodRows(scopeId, image.TableId, overlapping)
            | DelegateImage.Indexed indexed ->
                match! this.IndexedEntries(scopeId, image.TableId, indexed, periods) with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok entries -> return! this.PeriodRows(scopeId, image.TableId, entries)
            | DelegateImage.Whole ->
                match! this.Rows(scopeId, image) with
                | Error e -> return Error e
                | Ok rows ->
                    let others =
                        rows
                        |> Array.choose _.WrittenBy
                        |> Array.distinct
                        |> Array.filter (fun runId -> runId <> image.RunId)

                    let! known = async {
                        if Array.isEmpty others then
                            return Ok Map.empty
                        else
                            match! this.Head(scopeId, image.TableId) with
                            | Error e -> return Error e
                            | Ok head ->
                                let runs =
                                    head
                                    |> Option.map (fun h ->
                                        h.Commits |> List.map (fun c -> c.Run.RunId, c.Run) |> Map.ofList)
                                    |> Option.defaultValue Map.empty

                                match others |> Array.tryFind (runs.ContainsKey >> not) with
                                | Some missing ->
                                    return
                                        Error(
                                            sprintf
                                                "the rows of run %s name run %s as their writer, which table '%s' has no commit of"
                                                (DelegateFact.token image.Watermark)
                                                missing
                                                image.TableId
                                        )
                                | None -> return Ok runs
                    }

                    match known with
                    | Error e -> return Error e
                    | Ok known ->
                        let writerOf (row: DelegateStoredRow) =
                            match row.WrittenBy with
                            | Some runId when runId <> image.RunId -> known[runId]
                            | _ -> image

                        return Ok(rows |> Array.map (fun row -> row, writerOf row))
        }

    /// The rows of a committed state a read keeps, each with the run that
    /// wrote it and what that run mints with. Only the writers of the rows
    /// kept are asked what they mint with.
    member this.Attributed
        (scopeId: string, state: DelegateTableState, periods: TemporalExtent option, keep: DelegateStoredRow -> bool)
        : Async<Result<(DelegateStoredRow * DelegateRun * DelegateRunMinting) array, string>> =
        async {
            match! this.Written(scopeId, state, periods) with
            | Error e -> return Error e
            | Ok written -> return! this.Minted(scopeId, written |> Array.filter (fst >> keep))
        }

    /// Rows with the runs that wrote them, each with what its run mints with:
    /// each distinct writer asked once.
    member this.Minted
        (scopeId: string, kept: (DelegateStoredRow * DelegateRun) array)
        : Async<Result<(DelegateStoredRow * DelegateRun * DelegateRunMinting) array, string>> =
        async {
            let writers = kept |> Array.map snd |> Array.distinctBy _.RunId |> List.ofArray

            let rec mintings (remaining: DelegateRun list) (acc: Map<string, DelegateRunMinting>) = async {
                match remaining with
                | [] -> return Ok acc
                | run :: rest ->
                    match! this.Minting(scopeId, run) with
                    | Error e -> return Error e
                    | Ok minting -> return! mintings rest (Map.add run.RunId minting acc)
            }

            match! mintings writers Map.empty with
            | Error e -> return Error e
            | Ok byRun -> return Ok(kept |> Array.map (fun (row, run) -> row, run, byRun[run.RunId]))
        }

    /// One subject's rows of a committed state a read keeps, as `Attributed`
    /// answers them. Over the current state of a table kept in a period
    /// index, a range kept in blocks is read from the subject's block, which
    /// carries its rows' writers and what they mint with; every other range,
    /// and every other state, is read as `Attributed` reads it.
    member this.SubjectAttributed
        (
            scopeId: string,
            state: DelegateTableState,
            periods: TemporalExtent option,
            subject: string list,
            keep: DelegateStoredRow -> bool
        ) : Async<Result<(DelegateStoredRow * DelegateRun * DelegateRunMinting) array, string>> =
        async {
            match state.Image with
            | DelegateImage.Indexed indexed when List.isEmpty indexed.Undone ->
                let tableId = state.Run.TableId

                match! this.IndexRoot(scopeId, tableId, indexed.Root, indexed.Digest) with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok held ->
                    let ranges =
                        held.Ranges
                        |> List.filter (fun r -> FactTablePeriodIndex.meets periods r.Earliest r.Latest)

                    let tryBlock (range: FactTableRangeRef) = async {
                        let bucket = DelegateBlocks.bucketOf (DelegateBlocks.buckets range) subject
                        let! block = this.Block(scopeId, tableId, range, bucket)
                        return range, block
                    }

                    let! tried = Async.Parallel(List.map tryBlock ranges, FactTablePeriodLayout.ReadParallelism)

                    match
                        tried
                        |> Array.tryPick (function
                            | _, Error e -> Some e
                            | _ -> None)
                    with
                    | Some e -> return Error e
                    | None ->
                        let blocks = tried |> Array.choose (snd >> Result.toOption >> Option.flatten)

                        let unblocked =
                            tried
                            |> Array.filter (snd >> Result.toOption >> Option.flatten >> Option.isNone)
                            |> Array.map fst
                            |> List.ofArray

                        let overlaps (row: DelegateStoredRow) =
                            periods
                            |> Option.forall (fun p -> p.From < row.Period.To && row.Period.From < p.To)

                        let fromBlocks =
                            blocks
                            |> Array.collect (fun block ->
                                let runs = block.Runs |> List.map (fun r -> r.Run.RunId, r) |> Map.ofList

                                block.Rows
                                |> List.filter (fun row -> overlaps row && keep row)
                                |> List.map (fun row ->
                                    match row.WrittenBy |> Option.bind runs.TryFind with
                                    | Some writer ->
                                        Ok(
                                            row,
                                            writer.Run,
                                            {
                                                Provenance = writer.Provenance
                                                Inputs = writer.Inputs
                                                Method = writer.Method
                                            }
                                        )
                                    | None ->
                                        Error(
                                            sprintf
                                                "a row of block %d/%d of table '%s' names no writer the block records"
                                                block.Key
                                                block.Generation
                                                tableId
                                        ))
                                |> Array.ofList)

                        match
                            fromBlocks
                            |> Array.tryPick (function
                                | Error e -> Some e
                                | Ok _ -> None)
                        with
                        | Some e -> return Error e
                        | None ->
                            let! rest = async {
                                if List.isEmpty unblocked then
                                    return Ok [||]
                                else
                                    match! this.RangeEntries(scopeId, tableId, unblocked, [], periods) with
                                    | Error e -> return Error(FactTableWriteError.describe e)
                                    | Ok entries ->
                                        match! this.PeriodRows(scopeId, tableId, entries) with
                                        | Error e -> return Error e
                                        | Ok written ->
                                            return! this.Minted(scopeId, written |> Array.filter (fst >> keep))
                            }

                            match rest with
                            | Error e -> return Error e
                            | Ok rest ->
                                return
                                    Ok(
                                        Array.append (fromBlocks |> Array.choose Result.toOption) rest
                                        |> Array.sortBy (fun (r, _, _) -> r.Subject, r.Period.From, r.Period.To)
                                    )
            | _ -> return! this.Attributed(scopeId, state, periods, keep)
        }

    /// Each delegate's column in the rows of a committed state a read keeps,
    /// one array per delegate of the table in the order named, the rows read
    /// once for all of them: each cell with the run that wrote it and what
    /// that run mints with. A row with no value in a column has no cell in
    /// it. A read of one `subject` at the table's level reads the blocks that
    /// hold it.
    member this.Columns
        (
            scopeId: string,
            delegates: DelegateFact list,
            state: DelegateTableState,
            periods: TemporalExtent option,
            subject: string list option,
            keep: DelegateStoredRow -> bool
        ) : Async<Result<DelegateMintedRow array list, string>> =
        async {
            let! attributed =
                match subject with
                | Some subject -> this.SubjectAttributed(scopeId, state, periods, subject, keep)
                | None -> this.Attributed(scopeId, state, periods, keep)

            match attributed with
            | Error e -> return Error e
            | Ok attributed ->
                let cellsOf (delegateFact: DelegateFact) =
                    let column = delegateFact.Query.ValueColumn

                    attributed
                    |> Array.choose (fun (row, writer, minting) ->
                        row.Values
                        |> Map.tryFind column
                        |> Option.map (fun value -> {
                            Row = {
                                Subject = row.Subject
                                Period = row.Period
                                Value = value
                            }
                            Run = writer
                            Minting = minting
                        }))

                return Ok(List.map cellsOf delegates)
        }

    /// The delegate's column in the rows of a committed state a read keeps
    /// (`Columns`, for the one delegate).
    member this.Cells
        (
            scopeId: string,
            delegateFact: DelegateFact,
            state: DelegateTableState,
            periods: TemporalExtent option,
            subject: string list option,
            keep: DelegateStoredRow -> bool
        ) : Async<Result<DelegateMintedRow array, string>> =
        async {
            let! columns = this.Columns(scopeId, [ delegateFact ], state, periods, subject, keep)
            return columns |> Result.map List.exactlyOne
        }

    /// The provenance a committed run was opened with: `ComputedRun` when it
    /// kept none.
    member this.Provenance(scopeId: string, run: DelegateRun) : Async<Result<FactTableRunProvenance, string>> = async {
        let key = scopeId, run.TableId, run.Watermark.Sequence, run.Watermark.ContentDigest

        match provenanceCache.TryGet key with
        | Some provenance -> return Ok provenance
        | None ->
            match! FactTableRunProvenance.read storage scopeId (this.ProvenanceName run.RunId) with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok provenance ->
                // Kept whatever it says. A store read that fails twice in a
                // row reads as an absent blob, so a fault here can be kept as
                // `ComputedRun` for the life of the cache entry.
                provenanceCache.Set(key, provenance)
                return Ok provenance
    }

    /// What a committed run declared, read from its record. A
    /// run recorded before the record kept its options declared no inputs (a
    /// delegated table refused them) and kept its method, if any, beside the
    /// record.
    member this.Options(scopeId: string, run: DelegateRun) : Async<Result<FactTableRunOptions, string>> = async {
        let key = scopeId, run.TableId, run.Watermark.Sequence, run.Watermark.ContentDigest

        match optionsCache.TryGet key with
        | Some options -> return Ok options
        | None ->
            let! read = async {
                match! FactTableRunRecordIo.tryGet storage scopeId (this.RecordName run.RunId) with
                | Error e -> return Error e
                | Ok(Some record) when record.RecordVersion >= FactTableRunRecord.CurrentVersion ->
                    return Ok(FactTableRunOptions.ofRun record.Options)
                | Ok _ ->
                    match! FactTableBlobIo.tryGet<DeclaredMethod> storage scopeId (this.MethodName run.RunId) with
                    | Error e -> return Error e
                    | Ok method ->
                        return
                            Ok {
                                FactTableRunOptions.none with
                                    Method = method
                            }
            }

            match read with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok options ->
                optionsCache.Set(key, options)
                return Ok options
    }

    /// What a committed run mints its rows with: its provenance, and the
    /// inputs and method it declared.
    member this.Minting(scopeId: string, run: DelegateRun) : Async<Result<DelegateRunMinting, string>> = async {
        match! this.Provenance(scopeId, run) with
        | Error e -> return Error e
        | Ok provenance ->
            match! this.Options(scopeId, run) with
            | Error e -> return Error e
            | Ok options ->
                return
                    Ok {
                        Provenance = provenance
                        Inputs = options.Inputs
                        Method = options.Method
                    }
    }

    /// The certificates the table's runs have imported under, as of the
    /// committed run `current` — every lineage besides the delegate's own a
    /// quoted fact of the table can sit in. The table's record of them, which
    /// a run joins once it is settled, and `current`'s own, read from its
    /// provenance: a commit that never landed is never in the record.
    member this.ImportedLineages(scopeId: string, current: DelegateRun) : Async<Result<string list, string>> =
        this.ImportedLineages(scopeId, current, None)

    /// The same, with `current`'s provenance where the caller has just read
    /// it, so it is not read again.
    member this.ImportedLineages
        (scopeId: string, current: DelegateRun, read: FactTableRunProvenance option)
        : Async<Result<string list, string>> =
        async {
            let key =
                scopeId, current.TableId, current.Watermark.Sequence, current.Watermark.ContentDigest

            match lineageCache.TryGet key with
            | Some lineages -> return Ok lineages
            | None ->
                match! FactTableBlobIo.tryGet<string list> storage scopeId (this.LineagesName current.TableId) with
                | Error e -> return Error(FactTableWriteError.describe e)
                | Ok found ->
                    let! provenance =
                        match read with
                        | Some provenance -> async.Return(Ok provenance)
                        | None -> this.Provenance(scopeId, current)

                    match provenance with
                    | Error e -> return Error e
                    | Ok provenance ->
                        let own =
                            match provenance with
                            | ComputedRun -> []
                            | ImportedRun origins -> origins |> List.map _.CertificateRef

                        let known = found |> Option.defaultValue []

                        let lineages =
                            known
                            @ (own |> List.distinct |> List.filter (fun c -> not (List.contains c known)))

                        // Kept whatever the reads said, as `Provenance` keeps its
                        // answer; from a provenance the caller read, only one
                        // that was found.
                        match read, provenance with
                        | None, _
                        | Some _, ImportedRun _ -> lineageCache.Set(key, lineages)
                        | Some _, ComputedRun -> ()

                        return Ok lineages
        }

    /// Record the certificates an imported run adds to the table's
    /// lineages. A computed run adds none and writes nothing.
    member this.RecordLineages
        (scopeId: string, tableId: string, provenance: FactTableRunProvenance)
        : Async<Result<unit, FactTableWriteError>> =
        async {
            match provenance with
            | ComputedRun -> return Ok()
            | ImportedRun origins ->
                // Guarded where the store can guard it, so two commits that
                // import at once keep both runs' certificates.
                return!
                    DelegateTagged.update
                        storage
                        scopeId
                        (this.LineagesName tableId)
                        (fun (found: string list option) ->
                            let known = found |> Option.defaultValue []

                            let added =
                                origins
                                |> List.map _.CertificateRef
                                |> List.distinct
                                |> List.filter (fun c -> not (List.contains c known))

                            if List.isEmpty added then None else Some(known @ added))
        }

    /// Copy the current ranges of a table kept in a period index into blocks,
    /// and remove the blocks no committed root names any more. Reads what a
    /// read of the table reads today and writes nothing a commit reads, so a
    /// commit's cost is unchanged, a call that stops part-way leaves the
    /// table reading as it was, and two calls at once write the same bytes
    /// under the same names. A table with no period index is not walked.
    member this.Compact(scopeId: string, tableId: string) : Async<Result<DelegateCompactionReport, string>> = async {
        let none = {
            Tables = 0
            Ranges = 0
            Written = 0
            Removed = 0
            Skipped = []
        }

        match! this.PeriodHead(scopeId, tableId) with
        | Error e -> return Error(FactTableWriteError.describe e)
        | Ok None -> return Ok none
        | Ok(Some { Index = None }) -> return Ok none
        | Ok(Some({ Index = Some index } as head)) ->
            match! this.IndexRoot(scopeId, tableId, index, head.Current.Run.Watermark.ContentDigest) with
            | Error e -> return Error(FactTableWriteError.describe e)
            | Ok held ->
                let prefix = this.BlocksPrefix tableId
                let! listed = storage.List(scopeId, prefix)
                let present = Set.ofList listed

                // One range's missing blocks, from its part, its chunks and its
                // writers' mintings: the number written, or why none were.
                let copy (range: FactTableRangeRef) (missing: int list) = async {
                    match! this.IndexPart(scopeId, tableId, range) with
                    | Error e -> return Error(FactTableWriteError.describe e)
                    | Ok entries ->
                        match! this.PeriodRows(scopeId, tableId, entries) with
                        | Error e -> return Error e
                        | Ok written ->
                            let counted =
                                written |> Array.countBy (fst >> DelegateStoredRow.period) |> Map.ofArray

                            match
                                entries
                                |> List.tryFind (fun e ->
                                    counted.TryFind(e.From, e.To) |> Option.defaultValue 0 <> e.Rows)
                            with
                            | Some e ->
                                return
                                    Error(
                                        sprintf
                                            "period %s holds rows other than the %d its index records"
                                            (FactTablePeriodLayout.periodText e)
                                            e.Rows
                                    )
                            | None ->
                                match! this.Minted(scopeId, written) with
                                | Error e -> return Error e
                                | Ok minted ->
                                    let buckets = DelegateBlocks.buckets range

                                    let rec put (remaining: int list) (count: int) = async {
                                        match remaining with
                                        | [] -> return Ok count
                                        | bucket :: rest ->
                                            let rows =
                                                minted
                                                |> Array.filter (fun (row, _, _) ->
                                                    DelegateBlocks.bucketOf buckets row.Subject = bucket)

                                            let subjects =
                                                rows |> Array.map (fun (row, _, _) -> row.Subject) |> Set.ofArray

                                            let block: DelegateBlock = {
                                                Key = range.Key
                                                Generation = range.Generation
                                                RangeDigest = range.RangeDigest
                                                Bucket = bucket
                                                Buckets = buckets
                                                Runs =
                                                    rows
                                                    |> Array.distinctBy (fun (_, run, _) -> run.RunId)
                                                    |> Array.map (fun (_, run, minting) -> {
                                                        Run = run
                                                        Provenance = DelegateBlocks.narrow subjects minting.Provenance
                                                        Inputs = minting.Inputs
                                                        Method = minting.Method
                                                    })
                                                    |> List.ofArray
                                                Rows = rows |> Array.map (fun (row, _, _) -> row) |> List.ofArray
                                            }

                                            match!
                                                FactTableBlobIo.put
                                                    storage
                                                    scopeId
                                                    (DelegateBlocks.name prefix range bucket)
                                                    block
                                            with
                                            | Error e -> return Error(FactTableWriteError.describe e)
                                            | Ok() -> return! put rest (count + 1)
                                    }

                                    return! put missing 0
                }

                let rec walk (remaining: FactTableRangeRef list) (report: DelegateCompactionReport) = async {
                    match remaining with
                    | [] -> return report
                    | range :: rest ->
                        let missing =
                            [ 0 .. DelegateBlocks.buckets range - 1 ]
                            |> List.filter (fun b -> not (present.Contains(DelegateBlocks.name prefix range b)))

                        if List.isEmpty missing then
                            return! walk rest report
                        else
                            match! copy range missing with
                            | Ok written ->
                                return!
                                    walk rest {
                                        report with
                                            Ranges = report.Ranges + 1
                                            Written = report.Written + written
                                    }
                            | Error e ->
                                return!
                                    walk rest {
                                        report with
                                            Skipped =
                                                report.Skipped
                                                @ [ sprintf "table '%s', range %d: %s" tableId range.Key e ]
                                    }
                }

                let! copied = walk held.Ranges { none with Tables = 1 }

                // A block at or below the head's commit that is not its range's
                // current generation copies a state no reader of this head or
                // a later one is sent to; one above it was written by a call
                // that read a later head, and is left for that head's calls.
                let current = held.Ranges |> List.map (fun r -> r.Key, r.Generation) |> Map.ofList

                let stale =
                    listed
                    |> List.filter (fun name ->
                        match DelegateBlocks.parse prefix name with
                        | Some(key, generation) ->
                            generation <= head.Current.Run.Watermark.Sequence
                            && current.TryFind key <> Some generation
                        | None -> false)

                let! removed =
                    stale
                    |> List.map (fun name -> storage.Delete(scopeId, name))
                    |> Async.Sequential

                return
                    Ok {
                        copied with
                            Removed = removed |> Array.filter Result.isOk |> Array.length
                    }
    }

    /// Answer one typed read over a run's rows. The ONLY question the table
    /// is ever asked — so nothing a caller supplies can become a query.
    member this.Read
        (
            scopeId: string,
            delegateFact: DelegateFact,
            state: DelegateTableState,
            read: DelegateTableRead,
            freshnessOf: PopulationMember -> FactFreshness
        ) : Async<Result<DelegateTableAnswer, string>> =
        async {
            let overlaps (filter: TemporalExtent option) (period: TemporalExtent) =
                filter |> Option.forall (fun p -> p.From < period.To && period.From < p.To)

            let prefixMatches (prefix: string list option) (path: string list) =
                prefix
                |> Option.forall (fun p -> List.length path >= List.length p && List.truncate (List.length p) path = p)

            // The periods the read is over, and the rows it keeps: only those
            // periods' rows are read.
            let periods, keep =
                match read with
                | DelegateTableRead.Point(subject, periodOverlaps) ->
                    periodOverlaps,
                    (fun (r: DelegateStoredRow) -> r.Subject = subject && overlaps periodOverlaps r.Period)
                | DelegateTableRead.Ranked(prefix, periodOverlaps, _, _, _) ->
                    periodOverlaps, (fun r -> prefixMatches prefix r.Subject && overlaps periodOverlaps r.Period)
                | DelegateTableRead.ChildTotals periodOverlaps ->
                    periodOverlaps, (fun r -> overlaps periodOverlaps r.Period)

            match! this.Cells(scopeId, delegateFact, state, periods, None, keep) with
            | Error e -> return Error e
            | Ok cells ->
                match read with
                | DelegateTableRead.Point _ -> return cells |> Array.toList |> DelegateTableAnswer.Rows |> Ok

                | DelegateTableRead.Ranked(_, _, threshold, direction, topK) ->
                    let matched =
                        cells
                        |> Array.filter (fun m ->
                            threshold |> Option.forall (fun t -> ValueThreshold.satisfies t m.Row.Value))
                        |> Array.toList

                    let memberOf (minted: DelegateMintedRow) : PopulationMember * DelegateMintedRow =
                        // The id and lineage the row is minted under: its own run's.
                        let row = minted.Row

                        let draft =
                            DelegateMint.draft minted.Minting delegateFact minted.Run (MintedRow row)

                        {
                            FactId = DelegateMint.idOf draft
                            Subject = {
                                Hierarchy = delegateFact.Query.Hierarchy
                                Path = row.Subject
                            }
                            Magnitude = PopulationValue.comparable row.Value
                            PeriodFrom = Instant.toDateTime row.Period.From
                            PeriodTo = Instant.toDateTime row.Period.To
                            AsOf = minted.Run.Watermark.CommittedAt
                            MethodIdentity = Fact.methodIdentity draft.Method
                        },
                        minted

                    let members = matched |> List.map memberOf
                    let stats = PopulationStats.ofMembers freshnessOf (members |> List.map fst)

                    // The shared comparator, ids and all — the ranking an
                    // enumerating store would return over the same rows.
                    let ranked =
                        PopulationRanking.rankBy direction (fun (m, _) -> m.Magnitude) (fun (m, _) -> m.FactId) members

                    return
                        Ok(
                            DelegateTableAnswer.Ranked(
                                ranked |> List.truncate topK |> List.map snd,
                                stats,
                                List.length ranked > topK
                            )
                        )

                | DelegateTableRead.ChildTotals _ ->
                    let depth = delegateFact.Query.Level - 1

                    return
                        cells
                        |> Array.map _.Row
                        |> Array.groupBy (fun r -> List.truncate depth r.Subject, r.Period.From, r.Period.To)
                        |> Array.map (fun ((parent, _, _), children) ->
                            let first = children[0]

                            {
                                Parent = parent
                                Period = first.Period
                                Total =
                                    children
                                    |> Array.sumBy (fun c ->
                                        match c.Value with
                                        | Scalar d -> DecimalText.toDecimal d
                                        | _ -> 0m)
                                ChildCount = children.Length
                                AbsentCount =
                                    children
                                    |> Array.filter (fun c ->
                                        match c.Value with
                                        | Absent _ -> true
                                        | _ -> false)
                                    |> Array.length
                            })
                        |> Array.toList
                        |> DelegateTableAnswer.Totals
                        |> Ok
        }

    /// A reconstruction recorded beside the log, by id. A quote that cannot
    /// be read is an `Error`, never an absent quote: a download that fails is
    /// a `StorageFault`, a quote that does not read as its own fact the
    /// fault `FactIdMigrationRead.fault` names, and a quote that is a fact
    /// other than the one its id names an `IntegrityFault` naming that id
    /// (`FactIntegrity.heldUnder`). A quote is a stored fact: the
    /// specification's encoding, or the legacy saved shape a quote recorded
    /// before it (`FactStoreCodec.read`).
    member this.Quote(scopeId: string, factId: string) : Async<Result<Fact option, FactStoreError>> = async {
        let name = this.QuoteName factId

        match! FactTableBlobIo.tryDownload storage scopeId name with
        | Ok None -> return Ok None
        | Ok(Some bytes) ->
            let text = Text.Encoding.UTF8.GetString bytes

            return
                FactStoreCodec.read text
                |> Result.mapError (FactIdMigrationRead.fault "delegated quote" factId text)
                |> Result.bind (FactIntegrity.heldUnder factId)
                |> Result.map Some
        | Error e -> return Error(FactStoreError.StorageFault("delegated quote", FactTableWriteError.describe e))
    }

    /// Record a reconstruction beside the log (idempotent by id), in the
    /// specification's encoding (`FactWire.writeFact`).
    member this.RecordQuote(scopeId: string, fact: Fact) : Async<Result<unit, string>> = async {
        let name = this.QuoteName fact.FactId

        match FactWire.writeFact fact with
        | Error refusal -> return Error(sprintf "fact %s cannot be written: %s" fact.FactId (Refusal.describe refusal))
        | Ok text ->
            match! storage.Upload(scopeId, name, Text.Encoding.UTF8.GetBytes text) with
            | Ok _ -> return Ok()
            | Error e -> return Error(sprintf "write of '%s' failed: %s" name e)
    }

/// The lineages a delegate's quoted facts sit in: its own
/// method, and `Imported` under each certificate the table's runs imported
/// under. Every walk that retires quoted facts walks all of them.
module internal DelegateLineages =

    /// The path prefix a ranked read for the lineage
    /// `Imported certificateRef` pushes down over a run opened with
    /// `provenance`: the caller's prefix narrowed to the root member of the
    /// run's origin for that certificate. `Ok None` when the run holds no
    /// row in that lineage (no such origin, or a prefix outside its root);
    /// `Error roots` when several origins share the certificate, since one
    /// ranked read answers from one subtree.
    let importedPrefix
        (provenance: FactTableRunProvenance)
        (certificateRef: string)
        (requested: string list option)
        : Result<string list option option, string list> =
        let roots =
            match provenance with
            | ComputedRun -> []
            | ImportedRun origins ->
                origins
                |> List.filter (fun o -> o.CertificateRef = certificateRef)
                |> List.map _.RootMember
                |> List.distinct

        match roots with
        | [] -> Ok None
        | [ root ] ->
            match requested with
            | None
            | Some [] -> Ok(Some(Some [ root ]))
            | Some(first :: _) when first = root -> Ok(Some requested)
            | Some _ -> Ok None
        | several -> Error several

    /// Whether `fact`, in the lineage `method`, was minted by `delegateFact`
    /// from a run of its table other than `currentToken`.
    let isStale (delegateFact: DelegateFact) (currentToken: string) (method: MethodRef) (fact: Fact) : bool =
        Fact.methodIdentity fact.Method = Fact.methodIdentity method
        && FactInvalidation.isMintedUnderStaleRun { delegateFact with Method = method } currentToken fact

    /// The imported lineages' current heads a query narrowed by `narrow`
    /// returns, each paired with its lineage.
    let importedHeads
        (query: FactQuery -> Async<Fact list>)
        (delegateFact: DelegateFact)
        (lineages: string list)
        (narrow: FactQuery -> FactQuery)
        : Async<(MethodRef * Fact) list> =
        async {
            let! found =
                lineages
                |> List.map (fun certificateRef -> async {
                    let method = Imported certificateRef

                    let! heads =
                        query (
                            narrow {
                                FactQuery.all with
                                    Metric = Some delegateFact.Metric
                                    Method = Some method
                            }
                        )

                    return heads |> List.map (fun f -> method, f)
                })
                |> Async.Sequential

            return found |> List.concat
        }

/// Where one read of the delegated store is answered — decided once per call,
/// before anything is read: the inner store untouched, or the delegate's
/// table.
[<RequireQualifiedAccess>]
type internal ReadFrom =
    /// The inner store answers, untouched.
    | Inner
    /// The delegate's table answers; `importedCertificate` is the certificate
    /// the read was selected through when it named an imported lineage.
    | DelegateTable of delegateFact: DelegateFact * importedCertificate: string option

/// What a point read of a delegated table leaves the decorator to answer.
[<RequireQualifiedAccess>]
type internal DelegatedPoint =
    /// The current rows are ordinary heads in the inner store now (or the
    /// table never committed): the inner store answers, with its own
    /// selection, history and competition rules.
    | InnerAnswers
    /// The table answered: an `AsOf` read, or its refusal.
    | Answered of Fact list

/// The `IFactStore` decorator a delegated metric is read through. A
/// delegated metric's point and population reads are pushed down to
/// its table and the rows returned are minted as ordinary facts; every
/// other read, and every write, reaches the inner store untouched.
///
/// **Which reads are delegated.** A point read (`Query` /
/// `QueryWithCompetition`) naming a delegated metric and a subject at the
/// table's level; a population read (`QueryPopulation`) naming a delegated
/// metric and its hierarchy, at the table's level or at no level, for the
/// delegate's method or no particular one — or for `Imported c`
/// where `c` is a certificate the table's runs recorded importing under.
///
/// **A read naming a branch and no subject** (`SubjectBranch`, as a trigger,
/// a series and a slice ask) of a delegated metric in the table's hierarchy,
/// at the table's level or at no level, for the delegate's method or no
/// particular one, is answered from the table too: the rows under the branch
/// whose periods overlap the read's, each as the fact a quote of it would mint,
/// and none of them stored. It reads only the periods it names, and an `AsOf`
/// read of an exact-history table answers from the state current then. A read
/// naming neither — "every fact for this metric" — reaches the inner store,
/// which holds what was quoted: the walks that supersede quotes ask exactly
/// that. So does a read of superseded facts, and an `AsOf` read of a table
/// whose history is approximate.
///
/// **The row reads** (`IFactSeriesRowRead`, `IFactSliceRowRead`) answer as
/// `Query` does, as rows. A read the inner store answers is the inner store's
/// own row read, and is declined where the inner store offers none, so the
/// decorator never hides it. A read naming a branch of a delegated table is
/// answered from the table, every metric the table holds from one read of
/// its rows, each cell as the row of the fact a quote of it would mint, and
/// no fact made or stored. A point read the table answers is declined:
/// `Query` answers it by minting what it quotes.
type DelegatedFactStore
    internal
    (
        inner: IFactStore,
        tables: DelegateTableStore,
        delegates: DelegateFact list,
        registry: IMetricRegistry option,
        clock: unit -> DateTime
    ) =

    let now () = clock().ToUniversalTime()

    // The inner store under the read's one scope. A fault the inner store
    // reports is raised here and answered as itself at the interface
    // (`FactStoreResult.ofRead`), so a delegated read never turns a fault into
    // a shorter answer.
    let innerAssert (scope: ResolvedScope) (draft: FactDraft) : Async<Result<Fact, string>> = async {
        let! asserted = inner.Assert(scope, draft)
        return asserted |> Result.mapError FactStoreError.describe
    }

    let innerGet (scope: ResolvedScope) (factId: string) =
        inner.Get(scope, factId) |> FactStoreResult.orRaiseAsync

    let innerQuery (scope: ResolvedScope) (q: FactQuery) =
        inner.Query(scope, q) |> FactStoreResult.orRaiseAsync

    let innerQueryWithCompetition (scope: ResolvedScope) (q: FactQuery) =
        inner.QueryWithCompetition(scope, q) |> FactStoreResult.orRaiseAsync

    let innerChain (scope: ResolvedScope) (factId: string) =
        inner.QuerySupersessionChain(scope, factId) |> FactStoreResult.orRaiseAsync

    let innerPopulation (scope: ResolvedScope) (q: PopulationQuery) : Async<Result<PopulationResult, string>> = async {
        match! inner.QueryPopulation(scope, q) with
        | Ok result -> return Ok result
        | Error(FactStoreError.Refused reason) -> return Error reason
        | Error fault -> return raise (FactStoreFault fault)
    }

    let methodMatches (delegateFact: DelegateFact) (m: MethodRef option) =
        m
        |> Option.forall (fun m -> Fact.methodIdentity m = Fact.methodIdentity delegateFact.Method)

    let delegateOf (metric: MetricRef) =
        delegates |> List.tryFind (fun d -> d.Metric = metric)

    // A delegated table that cannot be read is a fault: raised here and
    // answered as `StorageFault` at the interface, never as a shorter answer.
    let orFault (d: DelegateFact) (read: Async<Result<'T, string>>) : Async<'T> = async {
        match! read with
        | Ok value -> return value
        | Error detail ->
            return raise (FactStoreFault(FactStoreError.StorageFault(sprintf "delegated table '%s'" d.TableId, detail)))
    }

    // A read naming `Imported c` is delegated when `c` is one of the
    // certificates the table's runs recorded importing under
    // (`DelegateTableStore.ImportedLineages`): the table holds that lineage's
    // rows, so asking only the inner store answered only what was already
    // quoted.
    let recordsImport (scope: ResolvedScope) (d: DelegateFact) (certificateRef: string) : Async<bool> = async {
        match! tables.Current(scope.ScopeId, d.TableId) |> orFault d with
        | None -> return false
        | Some state ->
            let! lineages = tables.ImportedLineages(scope.ScopeId, state.Run) |> orFault d
            return List.contains certificateRef lineages
    }

    let selectByMethod (scope: ResolvedScope) (d: DelegateFact) (m: MethodRef option) : Async<ReadFrom> = async {
        if methodMatches d m then
            return ReadFrom.DelegateTable(d, None)
        else
            match m with
            | Some(Imported certificateRef) ->
                let! recorded = recordsImport scope d certificateRef

                return
                    if recorded then
                        ReadFrom.DelegateTable(d, Some certificateRef)
                    else
                        ReadFrom.Inner
            | _ -> return ReadFrom.Inner
    }

    // Where a point read is answered, decided once for the call.
    let pointReadFrom (scope: ResolvedScope) (query: FactQuery) : Async<ReadFrom> = async {
        match query.Subject, query.Metric with
        // A subject outside the query's branch is no point read: the inner
        // store, which honours the branch, answers nothing.
        | Some subject, Some metric when FactQuery.admitsSubject query subject ->
            match delegateOf metric |> Option.filter (fun d -> DelegateFact.covers d subject) with
            | Some d -> return! selectByMethod scope d query.Method
            | None -> return ReadFrom.Inner
        | _ -> return ReadFrom.Inner
    }

    // Where a population read is answered, decided once for the call.
    let populationReadFrom (scope: ResolvedScope) (query: PopulationQuery) : Async<ReadFrom> = async {
        let shaped =
            delegateOf query.Metric
            |> Option.filter (fun d ->
                d.Query.Hierarchy = query.Hierarchy
                && (query.Level |> Option.forall (fun level -> level = d.Query.Level)))

        match shaped, query.Methods with
        | None, _ -> return ReadFrom.Inner
        | Some d, CanonicalMethodOnly
        | Some d, AllCompetingMethods -> return ReadFrom.DelegateTable(d, None)
        | Some d, OneMethod m -> return! selectByMethod scope d (Some m)
    }

    // Where a read naming a branch and no subject is answered, decided once
    // for the call: the table, when the branch can hold its rows.
    let branchReadFrom (scope: ResolvedScope) (query: FactQuery) : Async<ReadFrom> = async {
        match query.Subject, query.SubjectBranch, query.Metric with
        | None, Some branch, Some metric when not query.IncludeSuperseded ->
            match
                delegateOf metric
                |> Option.filter (fun d ->
                    branch.Hierarchy = d.Query.Hierarchy
                    && branch.Level |> Option.forall ((=) d.Query.Level)
                    && (query.AsOf.IsNone || d.History = SnapshotFidelity.Exact))
            with
            | Some d -> return! selectByMethod scope d query.Method
            | None -> return ReadFrom.Inner
        | _ -> return ReadFrom.Inner
    }

    /// Only the heads in the lineage a read named, when it was selected
    /// through an imported certificate; `identityOf` is a head's method
    /// identity.
    let inLineage (imported: string option) (identityOf: 'T -> string) (heads: 'T list) =
        match imported with
        | None -> heads
        | Some certificateRef ->
            let lineage = Fact.methodIdentity (Imported certificateRef)
            heads |> List.filter (fun h -> identityOf h = lineage)

    let factIdentity (f: Fact) = Fact.methodIdentity f.Method

    let policyOf (metric: MetricRef) =
        registry
        |> Option.bind (fun r -> r.TryGetMetric metric.Value)
        |> Option.map _.Staleness
        |> Option.defaultValue UntilSuperseded

    let refusal (delegateFact: DelegateFact) (detail: string) =
        DelegateRefusal.SourceUnavailable(delegateFact.TableId, detail)

    let read
        (scope: ResolvedScope)
        (d: DelegateFact)
        (state: DelegateTableState)
        (r: DelegateTableRead)
        (at: DateTime)
        =
        let policy = policyOf d.Metric

        tables.Read(
            scope.ScopeId,
            d,
            state,
            r,
            (fun m -> Freshness.deriveAt policy (Instant.ofDateTime m.AsOf) true (Instant.ofDateTime at))
        )

    // Mint rows of the CURRENT table as ordinary facts, in order, each under
    // the run that wrote it. A repeated read of an unchanged table re-asserts
    // identical tuples, which the store answers idempotently by content
    // address; a row a slice carried forward re-asserts the fact its own run
    // minted.
    let mint (scope: ResolvedScope) (d: DelegateFact) (rows: DelegateMintedRow list) = async {
        let rec go (remaining: DelegateMintedRow list) (acc: Fact list) = async {
            match remaining with
            | [] -> return Ok(List.rev acc)
            | minted :: rest ->
                match! innerAssert scope (DelegateMint.draft minted.Minting d minted.Run (MintedRow minted.Row)) with
                | Ok fact -> return! go rest (fact :: acc)
                | Error e -> return Error e
        }

        return! go rows []
    }

    // Quote rows of a state that is NO LONGER current: the fact minted while
    // it was current if there is one, else a reconstruction recorded beside
    // the log. Never an ordinary assertion — that would make a past value
    // the current head of its lineage.
    let quoteHistorical (scope: ResolvedScope) (d: DelegateFact) (rows: DelegateMintedRow list) = async {
        let rec go (remaining: DelegateMintedRow list) (acc: Fact list) = async {
            match remaining with
            | [] -> return Ok(List.rev acc)
            | minted :: rest ->
                let draft = DelegateMint.draft minted.Minting d minted.Run (MintedRow minted.Row)
                let rebuilt = DelegateMint.reconstruct draft minted.Run.Watermark.CommittedAt

                match! innerGet scope rebuilt.FactId with
                | Some stored -> return! go rest (stored :: acc)
                | None ->
                    match! tables.RecordQuote(scope.ScopeId, rebuilt) with
                    | Ok() -> return! go rest (rebuilt :: acc)
                    | Error e -> return Error e
        }

        return! go rows []
    }

    // The quoted heads of one subject, in the periods the read was over,
    // minted from a run that is no longer current and whose row the current
    // table no longer carries: superseded by an `Absent` under the current
    // run, so a stale value is never served as a current head. A row the
    // table carries is live whichever run wrote it; a quote of a period the
    // read did not read is not judged. A table read that fails fails the
    // read: the stale head it was to retire would otherwise be served as
    // current.
    let retireRemoved
        (scope: ResolvedScope)
        (d: DelegateFact)
        (run: DelegateRun)
        (subject: SubjectRef)
        (periods: TemporalExtent option)
        (live: DelegateMintedRow list)
        =
        async {
            let token = DelegateFact.token run.Watermark

            let! heads =
                innerQuery scope {
                    FactQuery.all with
                        Subject = Some subject
                        Metric = Some d.Metric
                        Method = Some d.Method
                }

            // The imported lineages too. A table that never imported records
            // none, and asks nothing more.
            let! lineages = tables.ImportedLineages(scope.ScopeId, run) |> orFault d

            let! imported =
                match lineages with
                | [] -> async.Return []
                | certificates ->
                    DelegateLineages.importedHeads (innerQuery scope) d certificates (fun q -> {
                        q with
                            Subject = Some subject
                    })

            let removed =
                (heads |> List.map (fun f -> d.Method, f)) @ imported
                |> List.filter (fun (method, f) ->
                    DelegateLineages.isStale d token method f
                    && periods |> Option.forall (fun p -> p.From < f.Period.To && f.Period.From < p.To)
                    && not (
                        live
                        |> List.exists (fun m -> m.Row.Period.From = f.Period.From && m.Row.Period.To = f.Period.To)
                    ))

            match removed with
            | [] -> return Ok()
            | _ ->
                let! minting = tables.Minting(scope.ScopeId, run) |> orFault d

                let rec retire (remaining: (MethodRef * Fact) list) = async {
                    match remaining with
                    | [] -> return Ok()
                    | (_, fact) :: rest ->
                        match! innerAssert scope (DelegateMint.draft minting d run (RemovedQuote fact)) with
                        | Ok _ -> return! retire rest
                        | Error e -> return Error e
                }

                return! retire removed
        }

    // The point door's refusal of an `AsOf` read the table cannot answer: a
    // typed `Absent` fact whose reason is the refusal, recorded beside the
    // log so the gate resolves it. Its id is content-addressed over the
    // question, so asking twice is one record.
    let refusedPoint
        (scope: ResolvedScope)
        (d: DelegateFact)
        (query: FactQuery)
        (reason: DelegateRefusal)
        (asOf: DateTime)
        =
        async {
            let subject =
                query.Subject
                |> Option.defaultValue {
                    Hierarchy = d.Query.Hierarchy
                    Path = []
                }

            let period = query.PeriodOverlaps |> Option.defaultValue DelegateMint.RecordPeriod

            let draft: FactDraft = {
                Subject = subject
                Metric = d.Metric
                Value = Absent(DelegateRefusal.describe reason)
                Period = period
                Method = d.Method
                Evidence = {
                    ResultRef = None
                    InputHashes = [ sprintf "refused:%s" (asOf.ToUniversalTime().ToString "o") ]
                    TriggerRef = None
                }
                Confidence = None
                Disclosure = d.Disclosure
            }

            let fact = DelegateMint.reconstruct draft asOf
            do! tables.RecordQuote(scope.ScopeId, fact) |> orFault d
            return [ fact ]
        }

    /// A point read the delegate's table answers.
    let pointFromTable
        (scope: ResolvedScope)
        (d: DelegateFact)
        (imported: string option)
        (query: FactQuery)
        : Async<DelegatedPoint> =
        async {
            let subject = query.Subject.Value

            let rowsOf (state: DelegateTableState) at = async {
                match!
                    read scope d state (DelegateTableRead.Point(subject.Path, query.PeriodOverlaps)) at
                    |> orFault d
                with
                | DelegateTableAnswer.Rows rows -> return rows
                | _ -> return []
            }

            let! current = tables.Current(scope.ScopeId, d.TableId) |> orFault d

            match query.AsOf, current with
            // Never committed: the table holds nothing, and neither does the
            // fact tier for it — the inner store answers (empty).
            | None, None -> return DelegatedPoint.InnerAnswers
            | None, Some state ->
                let! rows = rowsOf state (now ())
                let! _ = mint scope d rows |> orFault d
                do! retireRemoved scope d state.Run subject query.PeriodOverlaps rows |> orFault d
                // The minted facts are ordinary heads now, so the inner
                // store answers with its own selection, history and
                // competition rules intact.
                return DelegatedPoint.InnerAnswers
            | Some t, _ ->
                match d.History with
                | SnapshotFidelity.Approximate ->
                    let! refused =
                        refusedPoint scope d query (DelegateRefusal.ApproximateHistory(d.Metric.Value, d.TableId, t)) t

                    return DelegatedPoint.Answered refused
                | SnapshotFidelity.Exact ->
                    match! tables.At(scope.ScopeId, d.TableId, t) |> orFault d with
                    | None -> return DelegatedPoint.Answered []
                    | Some state ->
                        let isCurrent = current |> Option.exists (fun c -> c.Run.RunId = state.Run.RunId)

                        let! rows = rowsOf state t

                        let! facts =
                            (if isCurrent then
                                 mint scope d rows
                             else
                                 quoteHistorical scope d rows)
                            |> orFault d

                        return DelegatedPoint.Answered(inLineage imported factIdentity facts)
        }

    /// The cells a read naming a branch reads from one delegated table, for
    /// each of `reads` (delegates of that table) in the order named, the
    /// table's rows read once for all of them: the rows under the branch
    /// whose periods overlap the read's. `None` when the table never
    /// committed: the inner store answers (empty), as it does a point read.
    let branchCells
        (scope: ResolvedScope)
        (query: FactQuery)
        (reads: DelegateFact list)
        : Async<DelegateMintedRow array list option> =
        async {
            let d = List.head reads

            let! state =
                match query.AsOf with
                | None -> tables.Current(scope.ScopeId, d.TableId) |> orFault d
                | Some t -> tables.At(scope.ScopeId, d.TableId, t) |> orFault d

            match state with
            | None when query.AsOf.IsNone -> return None
            | None -> return Some(reads |> List.map (fun _ -> [||]))
            | Some state ->
                let admits = FactQuery.admitsSubject query

                let keep (row: DelegateStoredRow) =
                    admits {
                        Hierarchy = d.Query.Hierarchy
                        Path = row.Subject
                    }
                    && query.PeriodOverlaps
                       |> Option.forall (fun p -> p.From < row.Period.To && row.Period.From < p.To)

                // A branch naming one subject at the table's level reads the
                // blocks that hold it.
                let subject =
                    query.SubjectBranch
                    |> Option.bind _.PathPrefix
                    |> Option.filter (fun p -> List.length p = d.Query.Level)

                let! columns =
                    tables.Columns(scope.ScopeId, reads, state, query.PeriodOverlaps, subject, keep)
                    |> orFault d

                return Some columns
        }

    /// A read naming a branch the delegate's table answers: the rows under
    /// the branch whose periods overlap the read's, each as the fact a quote
    /// of it mints (the same id, at its run's commit), and none of them
    /// asserted. `None` when the table never committed.
    let branchFromTable
        (scope: ResolvedScope)
        (d: DelegateFact)
        (imported: string option)
        (query: FactQuery)
        : Async<Fact list option> =
        async {
            let! columns = branchCells scope query [ d ]

            return
                columns
                |> Option.map (fun columns ->
                    List.exactlyOne columns
                    |> Array.map (fun minted ->
                        DelegateMint.reconstruct
                            (DelegateMint.draft minted.Minting d minted.Run (MintedRow minted.Row))
                            minted.Run.Watermark.CommittedAt)
                    |> List.ofArray
                    |> inLineage imported factIdentity)
        }

    /// The answer a delegated table gives a read, or `None` when the inner
    /// store answers it.
    let fromTable (scope: ResolvedScope) (q: FactQuery) : Async<Fact list option> = async {
        match q.Subject with
        | None ->
            match! branchReadFrom scope q with
            | ReadFrom.Inner -> return None
            | ReadFrom.DelegateTable(d, imported) -> return! branchFromTable scope d imported q
        | Some _ ->
            match! pointReadFrom scope q with
            | ReadFrom.Inner -> return None
            | ReadFrom.DelegateTable(d, imported) ->
                match! pointFromTable scope d imported q with
                | DelegatedPoint.InnerAnswers -> return None
                | DelegatedPoint.Answered facts -> return Some facts
    }

    let query (scope: ResolvedScope) (q: FactQuery) : Async<Fact list> = async {
        match! fromTable scope q with
        | Some facts -> return facts
        | None -> return! innerQuery scope q
    }

    let queryWithCompetition (scope: ResolvedScope) (q: FactQuery) : Async<FactWithCompetition list> = async {
        match! fromTable scope q with
        | Some facts -> return facts |> List.map (fun f -> { Fact = f; CompetingMethods = [] })
        | None -> return! innerQueryWithCompetition scope q
    }

    // Where a row read of one metric is answered, decided once for the
    // call; `None` declines it. A point read the table answers is declined:
    // `Query` answers it by minting what it quotes, which a row read never
    // does.
    let rowReadFrom (scope: ResolvedScope) (query: FactQuery) : Async<ReadFrom option> = async {
        match query.Subject with
        | None ->
            let! from = branchReadFrom scope query
            return Some from
        | Some _ ->
            match! pointReadFrom scope query with
            | ReadFrom.Inner -> return Some ReadFrom.Inner
            | ReadFrom.DelegateTable _ -> return None
    }

    let innerSeriesRows (scope: ResolvedScope) (query: FactQuery) =
        match inner with
        | :? IFactSeriesRowRead as rows -> rows.QuerySeriesRows(scope, query)
        | _ -> async.Return None

    // The inner store's rows of `metrics`: one slice read where it offers
    // one, a series read a metric where it offers only that.
    let innerSliceRows (scope: ResolvedScope) (query: FactQuery) (metrics: MetricRef list) = async {
        match metrics, inner with
        | [], _ -> return Some []
        | _, (:? IFactSliceRowRead as rows) ->
            match! rows.QuerySliceRows(scope, query, metrics) with
            | Some groups when List.map fst groups = metrics -> return Some groups
            | _ -> return None
        | _, (:? IFactSeriesRowRead as rows) ->
            let rec read (answered: (MetricRef * FactSurfaceRow list) list) (remaining: MetricRef list) = async {
                match remaining with
                | [] -> return Some(List.rev answered)
                | metric :: rest ->
                    match! rows.QuerySeriesRows(scope, { query with Metric = Some metric }) with
                    | None -> return None
                    | Some found -> return! read ((metric, found) :: answered) rest
            }

            return! read [] metrics
        | _ -> return None
    }

    /// The rows of each of `metrics` under `query`, in the order named: the
    /// metrics a delegated table answers read from it, the table's rows read
    /// once for every metric it holds, each cell as the row of the fact a
    /// quote of it mints and none of them minted; every other metric from
    /// `innerRows`. `None` when any metric cannot be answered as rows.
    let rowsOf
        (scope: ResolvedScope)
        (query: FactQuery)
        (metrics: MetricRef list)
        (innerRows: MetricRef list -> Async<(MetricRef * FactSurfaceRow list) list option>)
        =
        async {
            let! routes =
                metrics
                |> List.map (fun metric -> async {
                    let! from = rowReadFrom scope { query with Metric = Some metric }
                    return metric, from
                })
                |> Async.Sequential

            if routes |> Array.exists (snd >> Option.isNone) then
                return None
            else
                let delegated =
                    routes
                    |> Array.choose (function
                        | metric, Some(ReadFrom.DelegateTable(d, imported)) -> Some(metric, d, imported)
                        | _ -> None)
                    |> List.ofArray

                let! fromTables =
                    delegated
                    |> List.groupBy (fun (_, d, _) -> d.TableId, d.Query.Hierarchy, d.Query.Level)
                    |> List.map (fun (_, reads) -> async {
                        match! branchCells scope query (reads |> List.map (fun (_, d, _) -> d)) with
                        // Never committed: the inner store answers these.
                        | None -> return []
                        | Some columns ->
                            return
                                List.map2
                                    (fun (metric, d, imported) (cells: DelegateMintedRow array) ->
                                        metric,
                                        cells
                                        |> Array.map (DelegateMint.surfaceRow d)
                                        |> List.ofArray
                                        |> inLineage imported _.Member.MethodIdentity)
                                    reads
                                    columns
                    })
                    |> Async.Sequential

                let fromTables = fromTables |> Seq.concat |> Map.ofSeq

                match! innerRows (metrics |> List.filter (fromTables.ContainsKey >> not)) with
                | None -> return None
                | Some fromInner ->
                    let fromInner = Map.ofList fromInner

                    return
                        Some(
                            metrics
                            |> List.map (fun metric ->
                                metric,
                                fromTables
                                |> Map.tryFind metric
                                |> Option.defaultWith (fun () -> fromInner[metric]))
                        )
        }

    let seriesRows (scope: ResolvedScope) (query: FactQuery) : Async<FactSurfaceRow list option> = async {
        match query.Metric with
        | None -> return! innerSeriesRows scope query
        | Some metric ->
            let! groups =
                rowsOf scope query [ metric ] (function
                    | [] -> async.Return(Some [])
                    | _ -> async {
                        let! rows = innerSeriesRows scope query
                        return rows |> Option.map (fun rows -> [ metric, rows ])
                      })

            return groups |> Option.map (List.exactlyOne >> snd)
    }

    // A row read that meets a fault declines, so the fault is reported by
    // the `Query` its caller falls back to.
    let declineOnFault (read: Async<'T option>) : Async<'T option> = async {
        try
            return! read
        with _ ->
            return None
    }

    /// A population read the delegate's table answers.
    let populationFromTable
        (scope: ResolvedScope)
        (d: DelegateFact)
        (imported: string option)
        (q: PopulationQuery)
        : Async<Result<PopulationResult, string>> =
        async {
            let declared =
                registry
                |> Option.bind (fun r -> r.TryGetMetric q.Metric.Value)
                |> Option.map _.Direction

            // The ordering first, as every store resolves it: a refusal costs
            // no table read (GP 9).
            match PopulationOrdering.resolve q.Metric.Value q.Ordering declared with
            | Error refused -> return Error refused
            | Ok direction ->
                let k = PopulationQuery.effectiveTopK q

                let empty: PopulationResult = {
                    Ranked = []
                    Direction = direction
                    EffectiveTopK = k
                    Truncated = false
                    Stats = PopulationStats.empty
                }

                // The path clauses as the ONE prefix the table's declared
                // query reads. A filter that query cannot express is refused
                // by name, before any table read: dropping it would rank a
                // wider population than the one asked about.
                let path =
                    match q.PathAnyOf, q.PathExclude with
                    | None, None -> Ok(Some q.PathPrefix)
                    | _ ->
                        match PopulationQuery.asOnePrefix q with
                        | UnderPrefix [] -> Ok(Some None)
                        | UnderPrefix prefix -> Ok(Some(Some prefix))
                        | NoSubject -> Ok None
                        | NotOnePrefix filter ->
                            Error(
                                sprintf
                                    "the population read for '%s' on delegated table '%s' is refused: the table's declared query reads one path prefix, and the %s filter asked for cannot be stated as one. Ask for one branch at a time, or drop the filter."
                                    q.Metric.Value
                                    d.TableId
                                    filter
                            )

                match path with
                | Error refused -> return Error refused
                | Ok None -> return Ok empty
                | Ok(Some pathPrefix) ->
                    let! current = tables.Current(scope.ScopeId, d.TableId) |> orFault d

                    let! target = async {
                        match q.AsOf, d.History with
                        | None, _ -> return Ok(current, true)
                        | Some t, SnapshotFidelity.Approximate ->
                            return
                                Error(
                                    DelegateRefusal.describe (
                                        DelegateRefusal.ApproximateHistory(d.Metric.Value, d.TableId, t)
                                    )
                                )
                        | Some t, SnapshotFidelity.Exact ->
                            let! found = tables.At(scope.ScopeId, d.TableId, t) |> orFault d

                            let isCurrent =
                                match current, found with
                                | Some c, Some f -> c.Run.RunId = f.Run.RunId
                                | _ -> false

                            return Ok(found, isCurrent)
                    }

                    match target with
                    | Error refused -> return Error refused
                    | Ok(None, _) -> return Ok empty
                    | Ok(Some state, isCurrent) ->
                        let at = q.AsOf |> Option.defaultValue (now ())

                        // A read for one imported lineage ranks the rows that
                        // lineage holds: those under the root member of the
                        // run's origin for that certificate, so the prefix is
                        // narrowed to it. A run with no origin for it holds no
                        // row in that lineage.
                        let! prefix = async {
                            match imported with
                            | None -> return Ok(Some pathPrefix)
                            | Some certificateRef ->
                                let! provenance = tables.Provenance(scope.ScopeId, state.Run) |> orFault d

                                return
                                    DelegateLineages.importedPrefix provenance certificateRef pathPrefix
                                    |> Result.mapError (fun roots ->
                                        sprintf
                                            "the population read for Imported %s on delegated table '%s' is refused: its run imports that certificate under %d root members (%s), and a ranked read over one imported lineage is answered from one root"
                                            certificateRef
                                            d.TableId
                                            (List.length roots)
                                            (String.concat ", " roots))
                        }

                        match prefix with
                        | Error refused -> return Error refused
                        | Ok None -> return Ok empty
                        | Ok(Some pathPrefix) ->
                            let pushed =
                                DelegateTableRead.Ranked(pathPrefix, q.PeriodOverlaps, q.Threshold, direction, k)

                            match! read scope d state pushed at |> orFault d with
                            | DelegateTableAnswer.Ranked(rows, stats, truncated) ->
                                let! facts =
                                    (if isCurrent then
                                         mint scope d rows
                                     else
                                         quoteHistorical scope d rows)
                                    |> orFault d

                                return
                                    Ok {
                                        Ranked = facts
                                        Direction = direction
                                        EffectiveTopK = k
                                        Truncated = truncated
                                        Stats = stats
                                    }
                            | _ -> return Ok empty
        }

    let population (scope: ResolvedScope) (q: PopulationQuery) : Async<Result<PopulationResult, string>> = async {
        match! populationReadFrom scope q with
        | ReadFrom.Inner -> return! innerPopulation scope q
        | ReadFrom.DelegateTable(d, imported) -> return! populationFromTable scope d imported q
    }

    let get (scope: ResolvedScope) (factId: string) : Async<Fact option> = async {
        match! innerGet scope factId with
        | Some fact -> return Some fact
        | None ->
            if List.isEmpty delegates then
                return None
            else
                match! tables.Quote(scope.ScopeId, factId) with
                | Ok quote -> return quote
                | Error fault -> return raise (FactStoreFault fault)
    }

    let chain (scope: ResolvedScope) (factId: string) : Async<Fact list> = async {
        match! innerChain scope factId with
        | [] ->
            match! get scope factId with
            | Some quote -> return [ quote ]
            | None -> return []
        | found -> return found
    }

    let runOf (scopeId: string) (metric: MetricRef) = async {
        match delegateOf metric with
        | None -> return Ok None
        | Some d ->
            match! tables.Current(scopeId, d.TableId) with
            | Error e -> return Error(refusal d e)
            | Ok state -> return Ok(state |> Option.map _.Run)
    }

    /// The composed delegate records, as declared.
    member _.Delegates = delegates

    /// The maintenance call that makes a series read of a delegated table
    /// cost a few blobs a range rather than a few a period: each current range
    /// of every delegated table of `scope` is copied, with what its rows'
    /// writers mint with, into blocks by subject, and the blocks of ranges
    /// since rewritten are removed. A read of one subject reads its block
    /// where it is current and reads as before where it is not, so a table
    /// the call never passed over reads as it always did. No commit reads or
    /// writes a block, and a call that stops part-way leaves every table
    /// reading as it was. A host calls it after a load, or on a schedule.
    member _.Compact(scope: ResolvedScope) : Async<DelegateCompactionReport> = async {
        let tableIds = delegates |> List.map _.TableId |> List.distinct

        let! each =
            tableIds
            |> List.map (fun tableId -> async {
                match! tables.Compact(scope.ScopeId, tableId) |> Async.Catch with
                | Choice1Of2(Ok report) -> return report
                | Choice1Of2(Error e) ->
                    return {
                        Tables = 0
                        Ranges = 0
                        Written = 0
                        Removed = 0
                        Skipped = [ sprintf "table '%s': %s" tableId e ]
                    }
                | Choice2Of2 ex ->
                    return {
                        Tables = 0
                        Ranges = 0
                        Written = 0
                        Removed = 0
                        Skipped = [ sprintf "table '%s': %s" tableId ex.Message ]
                    }
            })
            |> Async.Sequential

        return {
            Tables = each |> Array.sumBy _.Tables
            Ranges = each |> Array.sumBy _.Ranges
            Written = each |> Array.sumBy _.Written
            Removed = each |> Array.sumBy _.Removed
            Skipped = each |> Array.toList |> List.collect _.Skipped
        }
    }

    /// The delegate records advanced to their tables' current runs in a
    /// scope — the records as the fact tier holds them. A delegate whose
    /// table has never committed there keeps `Watermark = None`.
    member _.Current(scopeId: string) : Async<Result<DelegateFact list, DelegateRefusal>> = async {
        let! resolved =
            delegates
            |> List.map (fun d -> async {
                match! tables.Current(scopeId, d.TableId) with
                | Error e -> return Error(refusal d e)
                | Ok None -> return Ok d
                | Ok(Some state) -> return Ok(DelegateFact.advance state.Run d)
            })
            |> Async.Sequential

        return
            resolved
            |> Array.fold
                (fun acc r ->
                    match acc, r with
                    | Error e, _
                    | _, Error e -> Error e
                    | Ok xs, Ok d -> Ok(xs @ [ d ]))
                (Ok [])
    }

    interface IDelegatedFactWalks with
        member _.Delegates = delegates

        member _.CurrentRun(scope, metric) = runOf scope.ScopeId metric

        member _.CurrentRows(scope, metric, subjects) = async {
            let scopeId = scope.ScopeId

            match delegateOf metric with
            | None -> return Ok []
            | Some d ->
                match! tables.Current(scopeId, d.TableId) with
                | Error e -> return Error(refusal d e)
                | Ok None -> return Ok []
                | Ok(Some state) ->
                    let! answers =
                        subjects
                        |> List.distinct
                        |> List.map (fun path -> read scope d state (DelegateTableRead.Point(path, None)) (now ()))
                        |> Async.Sequential

                    return
                        answers
                        |> Array.fold
                            (fun acc answer ->
                                match acc, answer with
                                | Error e, _ -> Error e
                                | _, Error e -> Error(refusal d e)
                                | Ok xs, Ok(DelegateTableAnswer.Rows rows) -> Ok(xs @ (rows |> List.map _.Row))
                                | Ok xs, Ok _ -> Ok xs)
                            (Ok [])
        }

        member _.ChildTotals(scope, metric, periodOverlaps) = async {
            let scopeId = scope.ScopeId

            match delegateOf metric with
            | None -> return Ok []
            | Some d ->
                match! tables.Current(scopeId, d.TableId) with
                | Error e -> return Error(refusal d e)
                | Ok None -> return Ok []
                | Ok(Some state) ->
                    match! read scope d state (DelegateTableRead.ChildTotals periodOverlaps) (now ()) with
                    | Ok(DelegateTableAnswer.Totals totals) -> return Ok totals
                    | Ok _ -> return Ok []
                    | Error e -> return Error(refusal d e)
        }

    // The disclosure-taint index is the inner store's. Every fact a delegate
    // mints is asserted through the inner store, and a read naming no metric
    // (the whole-scope listing the index is rebuilt from) is never delegated,
    // so the index rebuilt from this store is exactly the inner store's. An
    // inner store that keeps no index is listed, as the gate would list this
    // one.
    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex(scope: ResolvedScope) =
            match inner with
            | :? IDisclosureTaintIndexSource as source -> source.ReadTaintIndex scope
            | _ -> async {
                let! all =
                    innerQuery scope {
                        FactQuery.all with
                            IncludeSuperseded = true
                    }

                return DisclosureTaintIndex.ofFacts all
              }

    // The browse's row reads. A metric no delegate answers is the inner
    // store's to answer as rows, where it can: the decorator never hides
    // the inner store's row read.
    interface IFactSeriesRowRead with
        member _.QuerySeriesRows(scope: ResolvedScope, query: FactQuery) = declineOnFault (seriesRows scope query)

    interface IFactSliceRowRead with
        member _.QuerySliceRows(scope: ResolvedScope, query: FactQuery, metrics: MetricRef list) =
            declineOnFault (rowsOf scope query metrics (innerSliceRows scope query))

    interface IFactStore with
        // Writes are the inner store's: a delegate never intercepts an
        // assertion (a hand assertion of a delegated metric is the "two
        // homes" the fact-table preflight warns about, not something this
        // layer re-routes).
        member _.Assert(scope: ResolvedScope, draft: FactDraft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope: ResolvedScope, drafts: FactDraft list) = inner.AssertBatch(scope, drafts)

        member _.Get(scope: ResolvedScope, factId: string) =
            FactStoreResult.ofRead "get" (get scope factId)

        member _.Query(scope: ResolvedScope, q: FactQuery) =
            FactStoreResult.ofRead "query" (query scope q)

        member _.QueryWithCompetition(scope: ResolvedScope, q: FactQuery) =
            FactStoreResult.ofRead "query" (queryWithCompetition scope q)

        member _.QuerySupersessionChain(scope: ResolvedScope, factId: string) =
            FactStoreResult.ofRead "supersession chain" (chain scope factId)

        member _.QueryPopulation(scope: ResolvedScope, q: PopulationQuery) = async {
            match! FactStoreResult.ofRead "population query" (population scope q) with
            | Ok(Ok result) -> return Ok result
            | Ok(Error refusal) -> return Error(FactStoreError.Refused refusal)
            | Error fault -> return Error fault
        }

/// What a commit does to the fact tier: advance each delegate's record, and
/// walk the facts quoted from earlier runs through the invalidation
/// path.
module internal DelegateRefresh =

    // A quoted fact's value re-read from the table's CURRENT run — the
    // recompute step of the invalidation walk for a delegated metric. A row the
    // current run no longer carries recomputes to an `Absent` in the fact's
    // lineage, so a stale value is superseded rather than left standing.
    //
    // Deliberately a function rather than an `IFactRecomputer`: that seam is
    // the deployment's compute engine, composed once per deployment, and the
    // refresh must not displace it or be displaced by it.
    let private recomputed
        (tables: DelegateTableStore)
        (delegateFact: DelegateFact)
        (scopeId: string)
        (state: DelegateTableState)
        (fact: Fact)
        : Async<Result<FactDraft, string>> =
        async {
            match! tables.Minting(scopeId, state.Run) with
            | Error e -> return Error e
            | Ok minting ->
                match!
                    tables.Read(
                        scopeId,
                        delegateFact,
                        state,
                        DelegateTableRead.Point(fact.Subject.Path, Some fact.Period),
                        (fun _ -> Fresh)
                    )
                with
                | Error e -> return Error e
                | Ok(DelegateTableAnswer.Rows rows) ->
                    match
                        rows
                        |> List.tryFind (fun m ->
                            m.Row.Period.From = fact.Period.From && m.Row.Period.To = fact.Period.To)
                    with
                    // A row the table carries is minted under the run that
                    // wrote it — for a row a slice carried forward, the fact
                    // that run minted.
                    | Some m -> return Ok(DelegateMint.draft m.Minting delegateFact m.Run (MintedRow m.Row))
                    | None -> return Ok(DelegateMint.draft minting delegateFact state.Run (RemovedQuote fact))
                | Ok _ -> return Ok(DelegateMint.draft minting delegateFact state.Run (RemovedQuote fact))
        }

    /// Refresh the delegates of one table after a commit, from the state the
    /// commit left it in: assert every delegate's record for the new run in
    /// one batch (each supersedes the last), then find the quoted heads minted under any other
    /// run (`FactInvalidation.staleDelegatedHeads` — the delegated form of the
    /// invalidation walk) in the periods `slice` holds (every period for
    /// `None`) and re-assert each from the new run, which supersedes it within
    /// its own lineage. A quote of a period outside the slice reads a row the
    /// commit did not touch, so re-asserting it would change nothing. `store` is the COMPOSED store, so
    /// every re-assertion reaches whatever decorates it (the coverage
    /// narrative's trigger among them). Returns the facts it superseded.
    let internal afterCommit
        (store: IFactStore)
        (tables: DelegateTableStore)
        (delegates: DelegateFact list)
        (scope: ResolvedScope)
        (state: DelegateTableState)
        (slice: TemporalExtent option)
        (provenance: FactTableRunProvenance option)
        : Async<Result<Fact list, string>> =
        async {
            let scopeId = scope.ScopeId
            let run = state.Run
            let tableId = run.TableId
            let token = DelegateFact.token run.Watermark

            // The run's imported lineages, read once for every delegate the
            // table binds, from the run's provenance where the caller read it.
            let! lineages = tables.ImportedLineages(scopeId, run, provenance)

            let rec walk (remaining: DelegateFact list) (acc: Fact list) = async {
                match remaining with
                | [] -> return Ok acc
                | d :: rest ->
                    let! own =
                        FactInvalidation.staleDelegatedHeads store scope d token
                        |> FactStoreResult.orRaiseAsync

                    // The imported lineages too.
                    let! imported = async {
                        match lineages with
                        | Ok(_ :: _ as certificates) ->
                            let! heads =
                                DelegateLineages.importedHeads
                                    (fun q -> store.Query(scope, q) |> FactStoreResult.orRaiseAsync)
                                    d
                                    certificates
                                    id

                            return
                                heads
                                |> List.filter (fun (method, f) -> DelegateLineages.isStale d token method f)
                                |> List.map snd
                        | _ -> return []
                    }

                    let stale =
                        own @ imported
                        |> List.filter (fun f ->
                            slice |> Option.forall (fun p -> p.From < f.Period.To && f.Period.From < p.To))

                    let rec supersede (facts: Fact list) (done': Fact list) = async {
                        match facts with
                        | [] -> return Ok done'
                        | fact :: more ->
                            match! recomputed tables d scopeId state fact with
                            | Error e -> return Error e
                            | Ok draft ->
                                match! store.Assert(scope, draft) with
                                | Error e -> return Error(FactStoreError.describe e)
                                | Ok _ -> return! supersede more (fact :: done')
                    }

                    match! supersede stale [] with
                    | Error e -> return Error e
                    | Ok superseded -> return! walk rest (acc @ superseded)
            }

            let bound = delegates |> List.filter (fun d -> d.TableId = tableId)

            // Every record in one batch, as the default writer asserts a
            // commit's facts: each metric's projections move once.
            match! store.AssertBatch(scope, bound |> List.map (fun d -> DelegateMint.recordDraft d run)) with
            | Error e -> return Error(FactStoreError.describe e)
            | Ok _ -> return! walk bound []
        }

/// What a commit call's write of its run's fence found.
[<RequireQualifiedAccess>]
type internal DelegateFenceHold =
    /// The call holds the fence; a renewal is written over this.
    | Holding of ETagCondition option
    /// The run has ended, as the fence records: its status, and why.
    | Ended of status: string * reason: string
    /// The call does not hold the fence, or cannot tell; it has issued nothing.
    | NotHeld of string

/// What an end of a run found.
[<RequireQualifiedAccess>]
type internal DelegateEnd =
    /// The run's record, ended, by this call or an earlier one.
    | Ended of FactTableRunRecord
    /// The run committed.
    | Committed of FactTableCommit
    /// Whether a call of the run can still move the head is not known, and
    /// nothing was written.
    | Unknown of string

/// What a call that settles a landed commit refreshes the fact tier from.
[<RequireQualifiedAccess>]
type internal DelegateSettleRefresh =
    /// The landing call: the state it landed, and its slice.
    | Landing of DelegateTableState * TemporalExtent option
    /// The table's current state, every period.
    | Everything

/// The `IFactTableWriter` that holds a delegated table: the
/// default writer's run lifecycle — open, stage, validate-all-or-nothing,
/// swap, watermark, change summary, one audit record — over rows kept by
/// period instead of facts. A table bound anywhere else is handed to `inner`
/// (the composed writer), so this is the one writer a module resolves.
///
/// A commit then refreshes the table's delegates through the composed store
/// (`store`, resolved per commit): the delegate records advance and every
/// fact quoted from an earlier run is superseded. A refresh that fails is
/// not a failed commit — the table has moved, and the read path re-mints
/// and retires on its own (a stale head is never served) — so the commit
/// reports success and the refresh is retried by the next commit.
type DelegateTableWriter
    internal
    (
        inner: IFactTableWriter option,
        tables: DelegateTableStore,
        events: IEventStore,
        registrations: IFactTableRegistry,
        registry: IMetricRegistry option,
        delegates: DelegateFact list,
        store: unit -> IFactStore option,
        clock: unit -> DateTime
    ) =

    let storage = tables.Storage

    let now () =
        let t = clock().ToUniversalTime()
        DateTime(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc)

    let isDelegated (tableId: string) =
        registrations.DestinationOf tableId = Some DelegateFact.Destination

    let hierarchyOf (table: FactTableDefinition) =
        registry |> Option.bind (fun r -> r.TryGetSubject table.Hierarchy)

    let passOn (tableId: string) =
        Error(FactTableNotBoundHere(tableId, registrations.DestinationOf tableId, DelegateFact.Destination))

    // A narrower read of a table this writer does not hold: asked of the
    // writer it is handed to, or refused as `passOn` refuses it.
    let handedOn
        (tableId: string)
        (read: IFactTableWriter -> Async<Result<'T, FactTableWriteError>>)
        : Async<Result<'T, FactTableWriteError>> =
        match inner with
        | Some w -> read w
        | None -> async {
            match registrations.TryGetTable tableId with
            | None -> return Error(FactTableUndeclared tableId)
            | Some _ -> return passOn tableId
          }

    // A record that opens or ends a run, as the default writer writes one.
    let putRecord (scopeId: string) (run: FactTableRunRecord) =
        FactTableRunRecordWrite.put storage scopeId tables.Root tables.RecordName run

    let loadRun (scopeId: string) (runId: string) = async {
        match! FactTableRunRecordIo.tryGet storage scopeId (tables.RecordName runId) with
        | Ok(Some run) -> return Ok(Some run)
        | Ok None -> return Ok None
        | Error e -> return Error e
    }

    let audit
        (scopeId: string)
        (table: FactTableDefinition)
        (run: FactTableRunRecord)
        (eventType: string)
        (outcome: string)
        (commit: FactTableCommit option)
        (reason: string option)
        =
        let payload: FactTableRunEvent = {
            TableId = table.Id
            RunId = run.RunId
            SchemaVersion = run.SchemaVersion
            Required = (table.Requirement = FactTableRequirement.Required)
            Outcome = outcome
            Commit = commit
            Reason = reason
            StagedRows = run.StagedRows
        }

        EventStore.writeOrRaise events {
            Id = Guid.NewGuid()
            OccurredAt = now ()
            ScopeId = scopeId
            SourceModule = FactEvents.SourceModule
            EventType = eventType
            Payload = FactTableBlobIo.serialize payload
        }

    // The orphan sweep over the delegate layout. An ended run's
    // staged rows are read by nothing (`stagedRows` reads an open run only),
    // and neither is a rejected or abandoned run's kept provenance; a
    // committed run's provenance STAYS, because its rows are minted under it
    // for as long as they are read.
    let orphanLayout: FactTableOrphanSweep.Layout = {
        StagedRoot = tables.StagedRoot
        ProvenanceRoots = [ tables.ProvenanceRoot; tables.MethodRoot ]
        RecordName = tables.RecordName
        KeepsProvenance =
            function
            | FactTableRunStatus.Committed _ -> true
            | _ -> false
    }

    // The runs the sweep need not read a record for, because their
    // provenance is kept: every run a head of the earlier layout records, and
    // each table's current run. Read only when there is kept provenance to
    // judge, so a scope that keeps none pays nothing for its tables.
    let committedRuns (scopeId: string) = async {
        let! kept =
            orphanLayout.ProvenanceRoots
            |> List.map (fun root -> storage.List(scopeId, root))
            |> Async.Sequential

        if kept |> Array.forall List.isEmpty then
            return Set.empty
        else
            let read (prefix: string) (runsOf: string -> Async<string list>) = async {
                let! names = storage.List(scopeId, prefix)
                let! runs = names |> List.map runsOf |> Async.Sequential
                return runs |> List.concat
            }

            // An unreadable head spares nothing; the sweep then reads each
            // run's record, which keeps a committed run's anyway.
            let! earlier =
                read tables.HeadsPrefix (fun name -> async {
                    match! FactTableBlobIo.tryGet<DelegateTableHead> storage scopeId name with
                    | Ok(Some head) -> return head.Commits |> List.map _.Run.RunId
                    | _ -> return []
                })

            let! current =
                read tables.PeriodHeadsPrefix (fun name -> async {
                    match! FactTableBlobIo.tryGet<DelegatePeriodHead> storage scopeId name with
                    | Ok(Some head) -> return [ head.Current.Run.RunId ]
                    | _ -> return []
                })

            return Set.ofList (earlier @ current)
    }

    let sweepOrphans (scopeId: string) = async {
        let! spared = committedRuns scopeId
        return! FactTableOrphanSweep.run storage scopeId orphanLayout spared
    }

    let sweepName = tables.Root + "sweep.json"

    // Reclaim what an ended run left, and what earlier ends were refused:
    // the staged rows of every ended run (listed beside the open runs'), and
    // the provenance and method of an ended run the layout does not keep,
    // found by name — never by listing what every committed run keeps.
    // Answers the runs still owed: a refused delete, or a record that could
    // not be read.
    let reclaim (scopeId: string) (ended: FactTableRunRecord) (owed: string list) = async {
        let! staged = storage.List(scopeId, tables.StagedRoot)

        let stagedByRun =
            staged
            |> List.choose (fun name ->
                let rest = name.Substring tables.StagedRoot.Length

                match rest.IndexOf '/' with
                | slash when slash > 0 -> Some(rest.Substring(0, slash), name)
                | _ -> None)
            |> List.groupBy fst
            |> List.map (fun (runId, names) -> runId, names |> List.map snd)
            |> Map.ofList

        let present (name: string) = async {
            let! exists = storage.Exists(scopeId, name)
            return if exists then Some name else None
        }

        // Whether the run is still owed after its leftovers' deletes.
        let settle (runId: string) = async {
            let! record =
                if runId = ended.RunId then
                    async.Return(Ok(Some ended))
                else
                    FactTableRunRecordIo.tryGet storage scopeId (tables.RecordName runId)

            match record with
            | Error _ -> return true
            | Ok None -> return false
            | Ok(Some run) ->
                match run.Status with
                | FactTableRunStatus.Open -> return false
                | status ->
                    let! provenance =
                        if orphanLayout.KeepsProvenance status then
                            async.Return [||]
                        else
                            [ tables.ProvenanceName runId; tables.MethodName runId ]
                            |> List.map present
                            |> Async.Sequential

                    let names =
                        (stagedByRun.TryFind runId |> Option.defaultValue [])
                        @ (provenance |> Array.choose id |> List.ofArray)

                    let! deleted =
                        names
                        |> List.map (fun name -> storage.Delete(scopeId, name))
                        |> Async.Sequential

                    return deleted |> Array.exists Result.isError
        }

        let candidates =
            ended.RunId :: owed @ (stagedByRun |> Map.keys |> List.ofSeq) |> List.distinct

        let! still = candidates |> List.map settle |> Async.Sequential
        return List.zip candidates (List.ofArray still) |> List.filter snd |> List.map fst
    }

    // The end of every run: its terminal record is persisted, so the run's
    // leftovers are reclaimed, and so are any earlier run's the store refused,
    // which the sweep record names. Nothing earlier is read unless it is owed,
    // so the end costs the same after five committed runs as after five
    // hundred. A scope with no sweep record (one written before it was kept)
    // is walked whole, once: the record is written when a walk leaves nothing
    // at rest. On a store with conditional writes, two ends that change the
    // record at once both keep what they changed: the later write is made over
    // the record the earlier left. On a store without them, a record lost to a
    // concurrent end's write leaves its leftovers to a host's `SweepOrphans`,
    // which always walks the whole scope.
    let endRun (scopeId: string) (ended: FactTableRunRecord) = async {
        match! DelegateTagged.tryGet<DelegateSweepRecord> storage scopeId sweepName with
        | Ok({ Value = Some record } as read) ->
            let! owed = reclaim scopeId ended record.Owed
            let settled = Set.difference (Set.ofList record.Owed) (Set.ofList owed)
            let added = Set.difference (Set.ofList owed) (Set.ofList record.Owed)

            if not (Set.isEmpty settled && Set.isEmpty added) then
                let change (found: DelegateSweepRecord option) =
                    let before = found |> Option.map _.Owed |> Option.defaultValue []

                    let after =
                        (before |> List.filter (settled.Contains >> not))
                        @ (added |> Set.filter (fun r -> not (List.contains r before)) |> List.ofSeq)

                    if after = before && found.IsSome then
                        None
                    else
                        Some { Owed = after }

                let! _ = DelegateTagged.updateFrom storage scopeId sweepName change read // best-effort-write: an unwritten record retries what it named at the next end
                ()
        | _ ->
            let! report = sweepOrphans scopeId

            // Create-only where the store can guard it, so a record an end
            // wrote meanwhile is never written over.
            if List.isEmpty report.Refused && List.isEmpty report.Unreadable then
                let! _ = DelegateTagged.put storage scopeId sweepName { Owed = [] } (Some IfAbsent) // best-effort-write: an unwritten record means the next end walks again
                ()
    }

    let stagedRows (scopeId: string) (runId: string) = async {
        let! names = storage.List(scopeId, tables.StagedPrefix runId)

        let rec load (remaining: string list) (acc: FactTableRow list list) = async {
            match remaining with
            | [] -> return Ok(acc |> List.rev |> List.concat)
            | name :: rest ->
                match! FactTableBlobIo.tryGet<FactTableRow list> storage scopeId name with
                | Ok(Some rows) -> return! load rest (rows :: acc)
                // Listed, so staged: a batch that reads as absent is a read that
                // failed, never a batch to leave out of the commit.
                | Ok None ->
                    return
                        Error(
                            FactTableStorageFailure(
                                sprintf
                                    "the staged rows '%s' of run %s were listed but could not be read; commit the run again"
                                    name
                                    runId
                            )
                        )
                | Error e -> return Error e
        }

        return! load (names |> List.sort) []
    }

    let periodText (period: TemporalExtent) =
        sprintf "%s..%s" ((Instant.toDateTime period.From).ToString "o") ((Instant.toDateTime period.To).ToString "o")

    // Why a period slice cannot be taken over an image holding rows stored
    // before rows were attributed: the slice would carry them forward, and a
    // carried row must name the run that wrote it.
    let unattributedRefusal (unattributed: DelegateStoredRow list) =
        let first = List.head unattributed

        sprintf
            "a period slice would carry forward %d row(s) stored before rows were attributed, the first [%s] at %s; record their attribution with the facts-attribute-delegate-rows operator task (toolup facts migrate --attribute-delegate-rows), or commit a whole-table run"
            unattributed.Length
            (String.concat "/" first.Subject)
            (periodText first.Period)

    // The rows a run opened with `slice` would carry over from the image at
    // `sequence` that name no writer — read from storage, never the cache, so
    // an attribution recorded since the image was cached is seen.
    let unattributedCarried (scopeId: string) (tableId: string) (sequence: int64) (slice: TemporalExtent) = async {
        match! tables.StoredImage(scopeId, tableId, sequence) with
        | Error e -> return Error e
        | Ok None -> return Ok []
        | Ok(Some image) ->
            return
                Ok(
                    image
                    |> List.filter (fun r ->
                        not (FactTableRunOptions.contains slice r.Period.From r.Period.To)
                        && not (DelegateStoredRow.isAttributed r))
                )
    }

    // How many of `rows` hold a comparable value, by column: the run's reach.
    let comparableOf (table: FactTableDefinition) (rows: DelegateStoredRow list) : Map<string, int> =
        table.Columns
        |> List.map (fun column ->
            column.Metric,
            rows
            |> List.filter (fun r ->
                r.Values
                |> Map.tryFind column.Metric
                |> Option.bind PopulationValue.comparable
                |> Option.isSome)
            |> List.length)
        |> Map.ofList

    // How many rows each subject has.
    let subjectsOf (rows: DelegateStoredRow list) : Map<string list, int> =
        rows |> List.countBy _.Subject |> Map.ofList

    // What a commit replaces and carries, from the table's current state: the
    // rows inside the run's slice (all of them for a whole-table run), the rows
    // a slice would split, the rows carried into the commit's own chunks (only
    // from a table stored before rows were kept by period), the periods that
    // keep their chunks, the periods replaced, the runs that wrote the carried
    // rows, and what the commit builds its period index from. Of a table in a
    // period index, only the ranges the slice and the run's rows (`starts`)
    // meet are read.
    let heldBy
        (scopeId: string)
        (table: FactTableDefinition)
        (slice: TemporalExtent option)
        (starts: DateTime list)
        (current: DelegateTableState option)
        =
        async {
            let inSlice (row: DelegateStoredRow) =
                slice
                |> Option.forall (fun s -> FactTableRunOptions.contains s row.Period.From row.Period.To)

            let storageFailure (detail: string) = Error(FactTableStorageFailure detail)

            let ofPeriods (held: FactTableIndexHeld) = async {
                let replacing, kept =
                    held.Entries |> List.partition (FactTablePeriodLayout.inSlice slice)

                match held.Entries |> List.filter (FactTablePeriodLayout.splits slice) with
                | _ :: _ as split ->
                    match! tables.PeriodRows(scopeId, table.Id, split) with
                    | Error e -> return storageFailure e
                    | Ok rows ->
                        return Ok([], rows |> Array.map fst |> List.ofArray, [], kept, replacing, Map.empty, held)
                | [] ->
                    match! tables.PeriodRows(scopeId, table.Id, replacing) with
                    | Error e -> return storageFailure e
                    | Ok rows ->
                        return Ok(rows |> Array.map fst |> List.ofArray, [], [], kept, replacing, Map.empty, held)
            }

            match current with
            | None -> return Ok([], [], [], [], [], Map.empty, FactTablePeriodIndex.unindexed [])
            | Some({
                       Image = DelegateImage.Periods entries
                   }) -> return! ofPeriods (FactTablePeriodIndex.unindexed entries)
            | Some({
                       Image = DelegateImage.Indexed indexed
                   }) ->
                match! tables.IndexHeld(scopeId, table.Id, indexed, slice, starts) with
                | Error e -> return Error e
                | Ok held -> return! ofPeriods held
            | Some({ Image = DelegateImage.Whole } as state) ->
                // A table stored before rows were kept by period is carried over:
                // its image, read from storage rather than the cache, so every row
                // carried keeps the attribution recorded for it.
                let c = state.Run

                match! tables.StoredImage(scopeId, table.Id, c.Watermark.Sequence) with
                | Error e -> return Error e
                // A head names its image: a missing one is never read as an empty
                // table, which would carry nothing and withdraw nothing.
                | Ok None ->
                    return storageFailure (sprintf "the rows of run %s are missing" (DelegateFact.token c.Watermark))
                | Ok(Some previous) ->
                    match! tables.Head(scopeId, table.Id) with
                    | Error e -> return storageFailure e
                    | Ok head ->
                        let runs =
                            head
                            |> Option.map (fun h -> h.Commits |> List.map (fun c -> c.Run.RunId, c.Run) |> Map.ofList)
                            |> Option.defaultValue Map.empty

                        let split =
                            match slice with
                            | Some s ->
                                previous
                                |> List.filter (fun r -> FactTableRunOptions.splits s r.Period.From r.Period.To)
                            | None -> []

                        return
                            Ok(
                                previous |> List.filter inSlice,
                                split,
                                previous |> List.filter (inSlice >> not),
                                [],
                                [],
                                runs,
                                FactTablePeriodIndex.unindexed []
                            )
        }

    // ─── The two-writer commit ───────────────────────────────────────────
    //
    // The head chain is the one truth about what landed; a run's record caches
    // it. A commit writes the head only over the head at its run's base
    // sequence, so of the attempts of one run at most one lands, and once the
    // head is past that base none can. Nothing is deleted, burned or ended on
    // a guess: an attempt's blobs go only when it is proved never to land,
    // and a run ends only when its fence proves that no call of it can move
    // the head. A read that fails, or finds nothing where a blob should be,
    // proves nothing; an outcome that cannot be proved is answered as not
    // known, and the commit is run again.

    // Whether every head write from the base of a run on settled the run of
    // the head it replaced: a proof that rests on the settling holds only then.
    let covers (head: DelegatePeriodHead) (baseSequence: int64) =
        match head.SettledFrom with
        | Some from -> from <= baseSequence
        | None -> false

    let nonce () = Guid.NewGuid().ToString("N")

    // A run's record, and the condition a write over it carries.
    let recordOver (scopeId: string) (runId: string) = async {
        match! DelegateTagged.tryGet<FactTableRunRecord> storage scopeId (tables.RecordName runId) with
        | Error e -> return Error e
        | Ok read ->
            return
                Ok {
                    read with
                        Value = read.Value |> Option.map FactTableRunRecord.ofStored
                }
    }

    // Move a run's record from what was read to `next`, over the record as it
    // was read where the store can guard it. Answers whether this call's
    // write moved it; what follows the move is `ended`'s.
    let moveRecord (scopeId: string) (read: DelegateTagged.Read<FactTableRunRecord>) (next: FactTableRunRecord) = async {
        match! DelegateTagged.put storage scopeId (tables.RecordName next.RunId) next read.Over with
        | Error e -> return Error e
        | Ok(DelegateTagged.Landed _) -> return Ok true
        | Ok DelegateTagged.Moved -> return Ok false
    }

    // The terminal audit of a run, as its record reads.
    let auditEnd (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) =
        match record.Status with
        | FactTableRunStatus.Committed c ->
            audit scopeId table record FactTableEvents.RunCommittedType "Committed" (Some c) reason
        | FactTableRunStatus.Rejected why ->
            audit scopeId table record FactTableEvents.RunRejectedType "Rejected" None (Some why)
        | FactTableRunStatus.Abandoned why ->
            audit scopeId table record FactTableEvents.RunAbandonedType "Abandoned" None (Some why)
        | FactTableRunStatus.Open -> async.Return()

    // What follows a run's terminal record, each part best-effort and safe to
    // do twice: the pointers and standing kept beside the record, and the
    // reclaim of what the run left.
    let followEnd (scopeId: string) (record: FactTableRunRecord) = async {
        try
            do! FactTableRunRecordWrite.follow storage scopeId tables.Root record
        with _ ->
            ()

        try
            do! endRun scopeId record
        with _ ->
            ()
    }

    // The audit, written first; an audit that cannot be written is answered
    // once what follows the record is done, so it loses nothing else.
    let audited (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) = async {
        try
            do! auditEnd scopeId table record reason
            return None
        with failure ->
            return Some failure
    }

    // Raise an audit failure kept until the work after it was done.
    let raiseKept (failure: exn option) =
        match failure with
        | Some failure -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw failure
        | None -> ()

    // A run whose record this call moved to its end: the audit first, then
    // what follows the record whether or not the audit was written. The
    // audit failure, if any, is the answer, for the caller to raise once
    // its own work is done.
    let ended (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) (reason: string option) = async {
        let! failure = audited scopeId table record reason
        do! followEnd scopeId record
        return failure
    }

    // A run found ended by a call that did not end it: what the call that
    // moved its record may not have finished is done here. The audit is
    // written unless the log holds it already, so a run some later call
    // touches is audited at least once. Answers an audit failure as `ended`
    // does.
    let completing (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) = async {
        let eventType =
            match record.Status with
            | FactTableRunStatus.Committed _ -> Some FactTableEvents.RunCommittedType
            | FactTableRunStatus.Rejected _ -> Some FactTableEvents.RunRejectedType
            | FactTableRunStatus.Abandoned _ -> Some FactTableEvents.RunAbandonedType
            | FactTableRunStatus.Open -> None

        match eventType with
        | None -> return None
        | Some eventType ->
            let! logged = events.ReadByType(scopeId, eventType)

            let found =
                logged
                |> List.exists (fun ev ->
                    ev.SourceModule = FactEvents.SourceModule
                    && (match
                            FactTableBlobIo.deserialize<FactTableRunEvent>
                                eventType
                                (Text.Encoding.UTF8.GetBytes ev.Payload)
                        with
                        | Ok payload -> payload.RunId = record.RunId && payload.TableId = table.Id
                        | Error _ -> false))

            let! failure =
                if found then
                    async.Return None
                else
                    audited scopeId table record None

            do! followEnd scopeId record
            return failure
    }

    // The same, raising an audit failure once the rest is done.
    let complete (scopeId: string) (table: FactTableDefinition) (record: FactTableRunRecord) = async {
        let! failure = completing scopeId table record
        raiseKept failure
    }

    // A commit whose outcome cannot be proved: nothing is deleted, and the
    // commit is run again.
    let unknown (runId: string) (sequence: int64) (why: string) =
        Error(
            FactTableStorageFailure(
                sprintf
                    "the outcome of the commit of run %s at sequence %d is not known (%s); nothing was deleted: run the commit again, or abandon the run and read the answer"
                    runId
                    sequence
                    why
            )
        )

    let fenceOf (call: string) (count: int) (committing: int64 option) (ended: (string * string) option) = {
        Call = call
        Count = count
        Committing = committing
        Ended = ended |> Option.map fst
        Reason = ended |> Option.map snd
    }

    // Take the run's fence for a commit call at `sequence`, before anything is
    // written under the sequence: over no fence, or over another call's.
    let holdFence (scopeId: string) (runId: string) (call: string) (sequence: int64) = async {
        match storage with
        | :? IConditionalBlobStorage ->
            let name = tables.FenceName runId
            let mine = fenceOf call 1 (Some sequence) None

            match! DelegateTagged.put storage scopeId name mine (Some IfAbsent) with
            | Ok(DelegateTagged.Landed over) -> return DelegateFenceHold.Holding over
            | Error e -> return DelegateFenceHold.NotHeld(FactTableWriteError.describe e)
            | Ok DelegateTagged.Moved ->
                match! DelegateTagged.tryGet<DelegateRunFence> storage scopeId name with
                | Error e -> return DelegateFenceHold.NotHeld(FactTableWriteError.describe e)
                | Ok read ->
                    match read.Value with
                    | None -> return DelegateFenceHold.NotHeld "the run's fence could not be read"
                    | Some fence ->
                        match fence.Ended with
                        | Some status -> return DelegateFenceHold.Ended(status, defaultArg fence.Reason "")
                        | None ->
                            match! DelegateTagged.put storage scopeId name mine read.Over with
                            | Ok(DelegateTagged.Landed over) -> return DelegateFenceHold.Holding over
                            | Ok DelegateTagged.Moved ->
                                return DelegateFenceHold.NotHeld "another call of the run took its fence"
                            | Error e -> return DelegateFenceHold.NotHeld(FactTableWriteError.describe e)
        | _ -> return DelegateFenceHold.Holding None
    }

    // Renew a held fence before a head write is issued again: the new hold
    // only when the renewal landed.
    let renewFence
        (scopeId: string)
        (runId: string)
        (call: string)
        (count: int)
        (sequence: int64)
        (held: ETagCondition option)
        =
        async {
            match held with
            | None -> return Some None
            | Some _ ->
                match!
                    DelegateTagged.put
                        storage
                        scopeId
                        (tables.FenceName runId)
                        (fenceOf call count (Some sequence) None)
                        held
                with
                | Ok(DelegateTagged.Landed over) -> return Some over
                | _ -> return None
        }

    // The sequence a commit over the head at `head` writes under, held by the
    // table's commit intent before anything is written there; the condition a
    // later write of the intent carries; whether a refresh of the fact tier
    // was missed; and whether that was read from an earlier release's mark.
    // The sequence after the head's, or after the intent's when that is
    // later: a sequence once taken is never taken again, whether its commit
    // landed, was given back (burned), or was left by a run that holds the
    // table no more (passed over). One held by a run still committing, or by
    // one that has committed since the head was read, refuses this commit. On
    // a store without conditional writes, the sequence after the head's, held
    // by nothing.
    let intend (scopeId: string) (table: FactTableDefinition) (runId: string) (head: int64) =
        let name = tables.IntentName table.Id
        let marker = tables.RefreshName table.Id

        let conflict (sequence: int64) =
            Error(FactTableCommitConflict(runId, head, sequence))

        let rec attempt (cas: IConditionalBlobStorage) (remaining: int) = async {
            let! downloaded = async {
                match! cas.DownloadWithETag(scopeId, name) with
                | Ok read -> return Ok(Some read)
                | Error _ ->
                    let! exists = storage.Exists(scopeId, name)

                    // Absent, or an existence check that failed: the intent is
                    // then written `IfAbsent`, which loses over one that is there.
                    if not exists then
                        return Ok None
                    else
                        match! cas.DownloadWithETag(scopeId, name) with
                        | Ok read -> return Ok(Some read)
                        | Error e ->
                            return
                                Error(
                                    FactTableStorageFailure(
                                        sprintf
                                            "the commit intent '%s' could not be read (%s); run the commit again. A read that fails on every retry (an intent the store cannot decrypt reads so) is a damaged intent: remove it only once every writer of table '%s' has stopped and every write a stopped commit issued has drained"
                                            name
                                            e
                                            table.Id
                                    )
                                )
            }

            let current =
                downloaded
                |> Result.bind (fun found ->
                    match found with
                    | None -> Ok None
                    | Some(bytes, etag) ->
                        match FactTableBlobIo.deserialize<DelegateCommitIntent> name bytes with
                        | Ok intent -> Ok(Some(intent, etag))
                        | Error e ->
                            Error(
                                FactTableStorageFailure(
                                    sprintf
                                        "the commit intent '%s' is corrupt (%s); remove it only once every writer of table '%s' has stopped, since a commit running meanwhile could share a sequence with the next"
                                        name
                                        (FactTableWriteError.describe e)
                                        table.Id
                                )
                            ))

            let! decided = async {
                match current with
                | Error e -> return Error e
                | Ok None -> return Ok(head + 1L)
                | Ok(Some(intent, _)) when intent.Sequence <= head -> return Ok(head + 1L)
                | Ok(Some(intent, _)) when intent.Released || intent.Run = runId -> return Ok(intent.Sequence + 1L)
                | Ok(Some(intent, _)) ->
                    match! loadRun scopeId intent.Run with
                    | Error e -> return Error e
                    | Ok(Some holder) ->
                        match holder.Status with
                        | FactTableRunStatus.Open when now () - holder.OpenedAt <= table.RefreshCadence ->
                            return conflict intent.Sequence
                        // Its run committed past the head this commit read.
                        | FactTableRunStatus.Committed c when c.Watermark.Sequence > head ->
                            return conflict c.Watermark.Sequence
                        | FactTableRunStatus.Committed _ -> return Ok(intent.Sequence + 1L)
                        | status ->
                            Diagnostics.Trace.TraceWarning(
                                sprintf
                                    "fact table '%s': the commit of run %s passes over sequence %d, held by run %s, which reads %s and holds the table no more"
                                    table.Id
                                    runId
                                    intent.Sequence
                                    intent.Run
                                    (FactTableRun.statusName status)
                            )

                            return Ok(intent.Sequence + 1L)
                    // A record that reads as absent may be a read that failed:
                    // the holder is never passed over on it. One that is gone
                    // for good is cleared by a host.
                    | Ok None ->
                        return
                            Error(
                                FactTableStorageFailure(
                                    sprintf
                                        "the record of run %s, which holds sequence %d of table '%s', could not be read; run the commit again. If every retry answers this, the record is gone: remove '%s' once every writer of table '%s' has stopped and every write a stopped commit issued has drained"
                                        intent.Run
                                        intent.Sequence
                                        table.Id
                                        name
                                        table.Id
                                )
                            )
            }

            // The mark a missed refresh left: the intent's, or, on a table
            // with no intent, an earlier release's.
            let! missed, marked = async {
                match current with
                | Ok(Some(intent, _)) -> return intent.Missed, false
                | _ ->
                    let! found = storage.Exists(scopeId, marker)
                    return found, found
            }

            match decided with
            | Error e -> return Error e
            | Ok next ->
                let mine: DelegateCommitIntent = {
                    Run = runId
                    Sequence = next
                    Released = false
                    Nonce = nonce ()
                    Missed = missed
                }

                let over =
                    match current with
                    | Ok(Some(_, etag)) -> IfMatch etag
                    | _ -> IfAbsent

                match! DelegateTagged.put storage scopeId name mine (Some over) with
                | Error e -> return Error e
                | Ok(DelegateTagged.Landed held) -> return Ok(next, held, missed, marked)
                | Ok DelegateTagged.Moved when remaining > 1 -> return! attempt cas (remaining - 1)
                | Ok DelegateTagged.Moved -> return Error(FactTableStorageFailure(sprintf "'%s' kept moving" name))
        }

        match storage with
        | :? IConditionalBlobStorage as cas -> attempt cas DelegateTagged.Attempts
        | _ -> async {
            let! missed = storage.Exists(scopeId, marker)
            return Ok(head + 1L, None, missed, missed)
          }

    // Burn the sequence an attempt held, once the attempt is proved never to
    // move the head: the next commit takes the sequence after it.
    let burn
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (sequence: int64)
        (missed: bool)
        (held: ETagCondition option)
        =
        async {
            match held with
            | Some _ ->
                let burned: DelegateCommitIntent = {
                    Run = runId
                    Sequence = sequence
                    Released = true
                    Nonce = nonce ()
                    Missed = missed
                }

                let! _ = DelegateTagged.put storage scopeId (tables.IntentName table.Id) burned held // best-effort-write: an intent not burned is passed over by the next commit once its run holds the table no more, and a retry of the run takes the sequence after it
                ()
            | None -> ()
        }

    // A refresh of the fact tier was missed: the next commit to land
    // refreshes every period.
    let markMissed (scopeId: string) (table: FactTableDefinition) = async {
        match storage with
        | :? IConditionalBlobStorage ->
            let! _ =
                DelegateTagged.update storage scopeId (tables.IntentName table.Id) (fun found ->
                    match found with
                    | Some(intent: DelegateCommitIntent) when intent.Missed -> None
                    | Some intent ->
                        Some {
                            intent with
                                Missed = true
                                Nonce = nonce ()
                        }
                    | None ->
                        Some {
                            Run = ""
                            Sequence = 0L
                            Released = true
                            Nonce = nonce ()
                            Missed = true
                        }) // best-effort-write: a refresh missed and not marked is retried by the read path, which retires stale heads on its own

            ()
        | _ ->
            let! _ = storage.Upload(scopeId, tables.RefreshName table.Id, Text.Encoding.UTF8.GetBytes "{}") // best-effort-write: a refresh missed and not marked is retried by the read path, which retires stale heads on its own
            ()
    }

    // A refresh of every period that a mark asked for is done: the mark is
    // cleared, only from the intent this commit still holds.
    let clearMissed
        (scopeId: string)
        (table: FactTableDefinition)
        (runId: string)
        (sequence: int64)
        (marked: bool)
        (held: ETagCondition option)
        =
        async {
            match held with
            | Some _ ->
                let cleared: DelegateCommitIntent = {
                    Run = runId
                    Sequence = sequence
                    Released = false
                    Nonce = nonce ()
                    Missed = false
                }

                let! _ = DelegateTagged.put storage scopeId (tables.IntentName table.Id) cleared held // best-effort-write: a mark left standing costs the next commit a refresh of every period, never a stale head
                ()
            | None -> ()

            if marked then
                let! _ = storage.Delete(scopeId, tables.RefreshName table.Id) // best-effort-write: a mark left standing costs the next commit a refresh of every period, never a stale head
                ()
        }

    // What a commit at `sequence` wrote, or would have: its chunks, its period
    // index, and an append-by-run table's commit record.
    let writtenAt (scopeId: string) (tableId: string) (sequence: int64) = async {
        let! chunked = storage.List(scopeId, tables.ChunksAt tableId sequence)
        let! parts = storage.List(scopeId, tables.PartsAt tableId sequence)
        let root = FactTablePeriodIndex.rootName (tables.IndexPrefix tableId) sequence
        return chunked @ parts @ [ root; tables.CommitName tableId sequence ]
    }

    // What a settled commit at `sequence` over `baseSequence` leaves the table
    // to reclaim: what the commit's base retired, and what every attempt the
    // commit passed over wrote. It runs in the call whose write moved the
    // run's record, from a base that call knows; a refused delete, or a call
    // that stops first, leaves bytes nothing reads, and nothing here fails
    // the commit.
    // The landing call knows what the base retired (`known`); any other call
    // reads it from the base's root.
    let tidyAfter
        (scopeId: string)
        (tableId: string)
        (known: string list option)
        (baseSequence: int64)
        (sequence: int64)
        =
        async {
            try
                let! retired = async {
                    match known with
                    | Some retired -> return retired
                    | None ->
                        match!
                            FactTableBlobIo.tryGet<FactTableIndexRoot>
                                storage
                                scopeId
                                (FactTablePeriodIndex.rootName (tables.IndexPrefix tableId) baseSequence)
                        with
                        | Ok(Some root) when baseSequence > 0L -> return root.Retired
                        | _ -> return []
                }

                let! skipped =
                    [ baseSequence + 1L .. sequence - 1L ]
                    |> List.map (writtenAt scopeId tableId)
                    |> Async.Sequential

                for name in retired @ (skipped |> List.concat) do
                    let! _ = storage.Delete(scopeId, name) // best-effort-write: what the head no longer names is read by nothing
                    ()
            with _ ->
                ()
        }

    // Refresh the fact tier from `state`, then read the head again: when it
    // names another commit, refresh again from that one, every period, until
    // the head is still. The last refresh a call makes is of a state that was
    // current when it ended, so a refresh that runs late is followed by one
    // of the commit after it. Answers whether the head was still.
    let refreshUntilStill
        (composed: IFactStore)
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        (state: DelegateTableState)
        (slice: TemporalExtent option)
        (own: string * FactTableRunProvenance)
        =
        let rec round (state: DelegateTableState) (slice: TemporalExtent option) (n: int) = async {
            let provenance = if state.Run.RunId = fst own then Some(snd own) else None

            // A refresh that raises is a refresh that failed.
            let! refreshed = async {
                try
                    return! DelegateRefresh.afterCommit composed tables delegates scope state slice provenance
                with failure ->
                    return Error failure.Message
            }

            match refreshed with
            | Error _ -> return false
            | Ok _ ->
                match! tables.State(scope.ScopeId, table.Id) with
                | Ok(Some now) when now.Run.Watermark = state.Run.Watermark -> return true
                | Ok(Some now) when n < DelegateTagged.Attempts -> return! round now None (n + 1)
                | _ -> return false
        }

        round state slice 1

    // The work of a commit that landed, by whichever call finds it: the
    // landing call, a later call of the run, or a call of another run, or an
    // end, that meets it in the head. Its imported lineages join the table's
    // record, the fact tier is refreshed, and its record moves to `Committed`;
    // the call whose record write moved it audits and ends the run, and a
    // call that finds it moved already completes what is undone (`complete`).
    // A record that is gone is recreated from the head, where the store can
    // guard the write. Then, best-effort,
    // what `afterwards` does and the tidy. Answers the commit; an error is
    // retryable, and the next call that meets the commit finishes the work.
    let settle
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        (landed: DelegateTableCommit)
        (refresh: DelegateSettleRefresh)
        (refreshed: bool -> Async<unit>)
        (afterwards: Async<unit>)
        (retired: string list option)
        (known: DelegateTagged.Read<FactTableRunRecord> option)
        =
        async {
            let scopeId = scope.ScopeId
            let runId = landed.Run.RunId
            let sequence = landed.Commit.Watermark.Sequence

            match! FactTableRunProvenance.read storage scopeId (tables.ProvenanceName runId) with
            | Error e -> return Error e
            | Ok provenance ->
                match! tables.RecordLineages(scopeId, table.Id, provenance) with
                | Error e -> return Error e
                | Ok() ->
                    match store () with
                    | None -> ()
                    | Some composed ->
                        let! still = async {
                            match refresh with
                            | DelegateSettleRefresh.Landing(state, slice) ->
                                return! refreshUntilStill composed scope table state slice (runId, provenance)
                            | DelegateSettleRefresh.Everything ->
                                match! tables.State(scopeId, table.Id) with
                                | Ok(Some current) ->
                                    return! refreshUntilStill composed scope table current None (runId, provenance)
                                | _ -> return false
                        }

                        do! refreshed still

                    // A record that is gone is recreated from what the head
                    // and the run's commit record hold; its declared inputs and
                    // slice are held nowhere else, and are lost. Its base is
                    // the commit record's; with none, the base is not known,
                    // and nothing is tidied from a guess.
                    let recreated () = async {
                        let! baseSequence = async {
                            match!
                                FactTableBlobIo.tryGet<DelegateCommitRecord>
                                    storage
                                    scopeId
                                    (tables.CommitName table.Id sequence)
                            with
                            | Ok(Some record) when record.Base.IsSome -> return record.Base
                            | _ -> return None
                        }

                        match! FactTableBlobIo.tryGet<DeclaredMethod> storage scopeId (tables.MethodName runId) with
                        | Error e -> return Error e
                        | Ok method ->
                            let opened =
                                FactTableRun.opened
                                    table.Id
                                    runId
                                    table.SchemaVersion
                                    landed.Commit.Watermark.CommittedAt
                                    (baseSequence |> Option.defaultValue (sequence - 1L))
                                    (FactTableRunOptions.toRun {
                                        FactTableRunOptions.none with
                                            Method = method
                                    })

                            return
                                Ok(
                                    {
                                        opened with
                                            StagedRows = landed.Commit.RowCount
                                            Status = FactTableRunStatus.Committed landed.Commit
                                    },
                                    baseSequence
                                )
                    }

                    // The record, as this call left it or found it ended;
                    // whether this call's write moved it; the base this call
                    // tidies from: only a call whose write moved the record
                    // tidies, and only from a base it knows, so the base a
                    // recreated record guesses drives no tidy in any call;
                    // whether it
                    // was recreated. The
                    // first write is made over the record the caller read,
                    // when it read it; a write refused over it reads again.
                    let rec transition (known: DelegateTagged.Read<FactTableRunRecord> option) (remaining: int) = async {
                        let! read =
                            match known with
                            | Some read -> async.Return(Ok read)
                            | None -> recordOver scopeId runId

                        match read with
                        | Error e -> return Error e
                        | Ok read ->
                            match read.Value with
                            // On a store without conditional writes a record that
                            // reads as gone may be a read that failed: nothing is
                            // written over it.
                            | None when not (storage :? IConditionalBlobStorage) ->
                                return
                                    Error(
                                        FactTableStorageFailure(
                                            sprintf "the record of run %s could not be read; run the commit again" runId
                                        )
                                    )
                            | None ->
                                match! recreated () with
                                | Error e -> return Error e
                                | Ok(record, baseSequence) ->
                                    match! moveRecord scopeId read record with
                                    | Error e -> return Error e
                                    | Ok true -> return Ok(record, true, baseSequence, true)
                                    | Ok false ->
                                        return
                                            Error(
                                                FactTableStorageFailure(
                                                    sprintf
                                                        "the record of run %s was missing and is there again; run the commit again"
                                                        runId
                                                )
                                            )
                            | Some record ->
                                match FactTableRun.tryOpen record with
                                // Committed by another call; or ended by a host of
                                // an earlier release, which ended runs unproved.
                                | Error _ -> return Ok(record, false, None, false)
                                | Ok opened ->
                                    let committed = FactTableRun.commit landed.Commit opened

                                    match! moveRecord scopeId read committed with
                                    | Error e -> return Error e
                                    | Ok true -> return Ok(committed, true, Some record.BaseSequence, false)
                                    | Ok false when remaining > 1 -> return! transition None (remaining - 1)
                                    | Ok false ->
                                        return
                                            Error(
                                                FactTableStorageFailure(
                                                    sprintf "the record of run %s kept moving" runId
                                                )
                                            )
                    }

                    let tidyFrom (baseSequence: int64 option) =
                        match baseSequence with
                        | Some baseSequence -> tidyAfter scopeId table.Id retired baseSequence sequence
                        | None -> async.Return()

                    match! transition known DelegateTagged.Attempts with
                    | Error e -> return Error e
                    | Ok(record, moved, baseSequence, recreated) ->
                        if moved then
                            let reason =
                                if recreated then
                                    Some
                                        "the run's record was missing and was recreated from the table's head; its declared inputs and slice are lost"
                                else
                                    None

                            let! failure = ended scopeId table record reason
                            do! afterwards
                            do! tidyFrom baseSequence
                            raiseKept failure
                        else
                            let! failure = completing scopeId table record
                            do! afterwards
                            raiseKept failure

                        return Ok landed.Commit
        }

    // End a run that has not committed, as `status` (`Rejected` or
    // `Abandoned`), once it is proved that no call of it can move the head:
    // its fence moves to the end over every call that could still issue, and
    // every head write such a call could land is retired, by a head past the
    // run's base or by a re-stamp of the head at it. Then its record, and from
    // the call whose record write moved it, the audit and the reclaim; a run
    // found ended is completed. What cannot be proved is answered as not
    // known, and nothing is written.
    let endWithProof
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        (runId: string)
        (status: string)
        (reason: string)
        =
        async {
            let scopeId = scope.ScopeId
            let call = nonce ()
            let fenceName = tables.FenceName runId
            let headName = tables.PeriodHeadName table.Id

            let close (status: string) (reason: string) (opened: OpenFactTableRun) =
                if status = "Abandoned" then
                    FactTableRun.abandon reason opened
                else
                    FactTableRun.reject reason opened

            // A record found ended: completed, and answered as it reads.
            let found (record: FactTableRunRecord) = async {
                do! complete scopeId table record

                match record.Status with
                | FactTableRunStatus.Committed c -> return Ok(DelegateEnd.Committed c)
                | _ -> return Ok(DelegateEnd.Ended record)
            }

            let rec writeEnd (status: string) (reason: string) (remaining: int) = async {
                match! recordOver scopeId runId with
                | Error e -> return Error e
                | Ok read ->
                    match read.Value with
                    | None -> return Ok(DelegateEnd.Unknown "the run's record could not be read")
                    | Some record ->
                        match FactTableRun.tryOpen record with
                        | Error _ -> return! found record
                        | Ok opened ->
                            let closed = close status reason opened

                            match! moveRecord scopeId read closed with
                            | Error e -> return Error e
                            | Ok true ->
                                let! failure = ended scopeId table closed None
                                raiseKept failure
                                return Ok(DelegateEnd.Ended closed)
                            | Ok false when remaining > 1 -> return! writeEnd status reason (remaining - 1)
                            | Ok false ->
                                return Error(FactTableStorageFailure(sprintf "the record of run %s kept moving" runId))
            }

            let ended = fenceOf call 1 None (Some(status, reason))

            // The fence moved to the end over `over`, the fence as read.
            let endOver (over: ETagCondition option) (again: unit -> Async<Result<DelegateEnd, FactTableWriteError>>) = async {
                match! DelegateTagged.put storage scopeId fenceName ended over with
                | Ok(DelegateTagged.Landed _) -> return! writeEnd status reason DelegateTagged.Attempts
                | Ok DelegateTagged.Moved -> return! again ()
                | Error e ->
                    return
                        Ok(
                            DelegateEnd.Unknown(
                                sprintf "the end's fence write was not answered (%s)" (FactTableWriteError.describe e)
                            )
                        )
            }

            let rec prove (round: int) : Async<Result<DelegateEnd, FactTableWriteError>> = async {
                if round > DelegateTagged.Attempts then
                    return Ok(DelegateEnd.Unknown "the run's fence kept moving")
                else
                    match! DelegateTagged.put storage scopeId fenceName ended (Some IfAbsent) with
                    | Ok(DelegateTagged.Landed _) -> return! writeEnd status reason DelegateTagged.Attempts
                    | Error e ->
                        return
                            Ok(
                                DelegateEnd.Unknown(
                                    sprintf
                                        "the end's fence write was not answered (%s)"
                                        (FactTableWriteError.describe e)
                                )
                            )
                    | Ok DelegateTagged.Moved ->
                        match! DelegateTagged.tryGet<DelegateRunFence> storage scopeId fenceName with
                        | Error e -> return Ok(DelegateEnd.Unknown(FactTableWriteError.describe e))
                        | Ok fread ->
                            match fread.Value with
                            | None -> return! prove (round + 1)
                            | Some fence when fence.Ended.IsSome ->
                                return!
                                    writeEnd fence.Ended.Value (defaultArg fence.Reason reason) DelegateTagged.Attempts
                            | Some _ ->
                                // A call of the run holds the fence: what could it
                                // still land?
                                match! DelegateTagged.tryGet<DelegatePeriodHead> storage scopeId headName with
                                | Error e -> return Ok(DelegateEnd.Unknown(FactTableWriteError.describe e))
                                | Ok hread ->
                                    match hread.Value with
                                    | None ->
                                        return
                                            Ok(
                                                DelegateEnd.Unknown
                                                    "the table's head could not be read, or the run is the table's first: a commit of another run proves it"
                                            )
                                    | Some head when head.Current.Run.RunId = runId ->
                                        let! settled =
                                            settle
                                                scope
                                                table
                                                head.Current
                                                DelegateSettleRefresh.Everything
                                                (fun still ->
                                                    if still then async.Return() else markMissed scopeId table)
                                                (async.Return())
                                                None
                                                None

                                        return settled |> Result.map DelegateEnd.Committed
                                    | Some head ->
                                        match! recordOver scopeId runId with
                                        | Error e -> return Ok(DelegateEnd.Unknown(FactTableWriteError.describe e))
                                        | Ok read ->
                                            match read.Value with
                                            | None ->
                                                return Ok(DelegateEnd.Unknown "the run's record could not be read")
                                            | Some record ->
                                                let at = head.Current.Commit.Watermark.Sequence

                                                match record.Status with
                                                | FactTableRunStatus.Committed _
                                                | FactTableRunStatus.Rejected _
                                                | FactTableRunStatus.Abandoned _ -> return! found record
                                                | FactTableRunStatus.Open when at > record.BaseSequence ->
                                                    if covers head record.BaseSequence then
                                                        return! endOver fread.Over (fun () -> prove (round + 1))
                                                    else
                                                        return
                                                            Ok(
                                                                DelegateEnd.Unknown
                                                                    "a host of an earlier release wrote the table's head since the run's base"
                                                            )
                                                | FactTableRunStatus.Open ->
                                                    // At its base: every condition a call of the
                                                    // run read is retired by a write of new bytes.
                                                    let restamped = { head with Stamp = nonce () }

                                                    match!
                                                        DelegateTagged.put storage scopeId headName restamped hread.Over
                                                    with
                                                    | Ok(DelegateTagged.Landed _) ->
                                                        return! endOver fread.Over (fun () -> prove (round + 1))
                                                    | Ok DelegateTagged.Moved -> return! prove (round + 1)
                                                    | Error e ->
                                                        return
                                                            Ok(
                                                                DelegateEnd.Unknown(
                                                                    sprintf
                                                                        "the head's re-stamp was not answered (%s)"
                                                                        (FactTableWriteError.describe e)
                                                                )
                                                            )
            }

            match! recordOver scopeId runId with
            | Error e -> return Ok(DelegateEnd.Unknown(FactTableWriteError.describe e))
            | Ok read ->
                match read.Value with
                | None -> return Ok(DelegateEnd.Unknown "the run's record could not be read")
                | Some record ->
                    match record.Status with
                    | FactTableRunStatus.Committed _
                    | FactTableRunStatus.Rejected _
                    | FactTableRunStatus.Abandoned _ -> return! found record
                    | FactTableRunStatus.Open ->
                        match storage with
                        | :? IConditionalBlobStorage -> return! prove 1
                        | _ -> return! writeEnd status reason DelegateTagged.Attempts
        }

    // Refuse a run at its commit, once it is proved never to land: a run that
    // has committed answers its commit, and one whose end cannot be proved is
    // left open and answers the refusal.
    let reject
        (scope: ResolvedScope)
        (table: FactTableDefinition)
        (run: OpenFactTableRun)
        (error: FactTableWriteError)
        =
        async {
            match! endWithProof scope table run.Record.RunId "Rejected" (FactTableWriteError.describe error) with
            | Error e -> return Error e
            | Ok(DelegateEnd.Committed commit) -> return Ok commit
            | Ok _ -> return Error error
        }

    let commit (scope: ResolvedScope) (opened: OpenFactTableRun) known (table: FactTableDefinition) = async {
        let scopeId = scope.ScopeId
        let run = opened.Record
        let options = FactTableRunOptions.ofRun run.Options
        let call = nonce ()

        // The committed commit the head names, whole.
        let named (periodHead: DelegatePeriodHead option) = async {
            match periodHead with
            | Some head -> return Ok(Some head.Current)
            | None -> return! tables.Committed(scopeId, table.Id)
        }

        // Read again, not taken from the open: this read is what detects a
        // concurrent writer, one the claim did not keep out (a run past its
        // cadence, or a store without conditional writes), and, on a store
        // with conditional writes, what the head write is made over. A table
        // that had a head when the run opened and reads as having none proves
        // nothing: it is read once more.
        let! based = async {
            match! tables.CommitBase(scopeId, table.Id) with
            | Ok(None, None, _) when run.BaseSequence > 0L -> return! tables.CommitBase(scopeId, table.Id)
            | read -> return read
        }

        match based with
        | Error e -> return Error e
        | Ok(periodHead, current, headOver) ->
            let sequence =
                current |> Option.map _.Run.Watermark.Sequence |> Option.defaultValue 0L

            let stale = FactTableCommitConflict(run.RunId, run.BaseSequence, sequence)

            match current with
            // The head is this run's: a call of it landed and stopped before
            // the run was settled. The commit is settled here.
            | Some state when state.Run.RunId = run.RunId ->
                match! named periodHead with
                | Error e -> return Error e
                | Ok(Some landed) when landed.Run.RunId = run.RunId ->
                    return!
                        settle
                            scope
                            table
                            landed
                            DelegateSettleRefresh.Everything
                            (fun still -> if still then async.Return() else markMissed scopeId table)
                            (async.Return())
                            None
                            None
                | Ok _ -> return! reject scope table opened stale
            // A head read before the run's base was read wrong (a read that
            // failed and answered nothing), or removed by a host: it proves
            // nothing, and ends nothing.
            | _ when sequence < run.BaseSequence ->
                return
                    Error(
                        FactTableStorageFailure(
                            sprintf
                                "the head of table '%s' reads at commit %d, before run %s's base %d: the read failed, or the head was removed; nothing was changed: run the commit again"
                                table.Id
                                sequence
                                run.RunId
                                run.BaseSequence
                        )
                    )
            | _ when sequence <> run.BaseSequence -> return! reject scope table opened stale
            | _ ->
                // A landed run is settled before anything is built over it, so
                // a run's record reads `Committed` before a head replaces the
                // head that names it. On a store without conditional writes no
                // other run's record is written: a record read there may be a
                // read that failed, and nothing guards the write.
                let! built = async {
                    match current with
                    | None -> return Ok()
                    | Some _ when not (storage :? IConditionalBlobStorage) -> return Ok()
                    | Some state ->
                        match! loadRun scopeId state.Run.RunId with
                        | Error e -> return Error e
                        | Ok(Some { Status = FactTableRunStatus.Open })
                        | Ok None ->
                            match! named periodHead with
                            | Error e -> return Error e
                            | Ok None -> return Ok()
                            | Ok(Some landed) ->
                                let! settled =
                                    settle
                                        scope
                                        table
                                        landed
                                        DelegateSettleRefresh.Everything
                                        (fun still -> if still then async.Return() else markMissed scopeId table)
                                        (async.Return())
                                        None
                                        None

                                return settled |> Result.map ignore
                        // Only a host of an earlier release ends a run whose
                        // head landed: said aloud, and passed.
                        | Ok(Some({
                                      Status = FactTableRunStatus.Rejected _ | FactTableRunStatus.Abandoned _
                                  } as ended)) ->
                            Diagnostics.Trace.TraceWarning(
                                sprintf
                                    "fact table '%s': the head names run %s, which reads %s; the commit of run %s builds over it"
                                    table.Id
                                    ended.RunId
                                    (FactTableRun.statusName ended.Status)
                                    run.RunId
                            )

                            return Ok()
                        | Ok(Some _) -> return Ok()
                }

                // Every head write over this one settled the head it replaced,
                // from the sequence the head it replaces says, or from here.
                let settledFrom =
                    match periodHead with
                    | None -> Some run.BaseSequence
                    | Some head ->
                        match head.SettledFrom with
                        | Some from -> Some from
                        | None -> Some head.Current.Commit.Watermark.Sequence

                let! staged = async {
                    match built with
                    | Error e -> return Error e
                    | Ok() -> return! stagedRows scopeId run.RunId
                }

                match staged with
                | Error e -> return Error e
                | Ok rows ->
                    let defects =
                        FactTableValidation.defects table (hierarchyOf table) (List.indexed rows)
                        @ FactTableValidation.outsideSlice table options.Slice (List.indexed rows)
                        |> List.sortBy _.Position

                    match defects with
                    | _ :: _ as defects -> return! reject scope table opened (FactTableRowsRejected(run.RunId, defects))
                    | [] ->
                        let starts = rows |> List.map (fun r -> Instant.toDateTime r.Period.From)

                        match! heldBy scopeId table options.Slice starts current with
                        | Error e -> return Error e
                        | Ok(replaced, split, carried, kept, replacing, carriedRuns, held) ->
                            let unattributed = carried |> List.filter (DelegateStoredRow.isAttributed >> not)

                            match split, unattributed with
                            | first :: _, _ ->
                                let reason =
                                    sprintf
                                        "the slice splits %d committed row(s), the first [%s] at %s; a slice must contain each committed row it overlaps"
                                        split.Length
                                        (String.concat "/" first.Subject)
                                        (periodText first.Period)

                                return! reject scope table opened (FactTableRunOptionsRefused(table.Id, reason))
                            | [], _ :: _ ->
                                return!
                                    reject
                                        scope
                                        table
                                        opened
                                        (FactTableRunOptionsRefused(table.Id, unattributedRefusal unattributed))
                            | [], [] ->
                                match! intend scopeId table run.RunId sequence with
                                | Error(FactTableCommitConflict _ as conflict) ->
                                    return! reject scope table opened conflict
                                | Error e -> return Error e
                                | Ok(next, holding, missed, marked) ->
                                    match! holdFence scopeId run.RunId call next with
                                    // Nothing is written under the sequence, and
                                    // no head write was issued: it is burned.
                                    | DelegateFenceHold.NotHeld why ->
                                        do! burn scopeId table run.RunId next missed holding

                                        return
                                            Error(
                                                FactTableStorageFailure(
                                                    sprintf
                                                        "the commit of run %s could not hold the run's fence (%s); nothing was written: run the commit again"
                                                        run.RunId
                                                        why
                                                )
                                            )
                                    | DelegateFenceHold.Ended(status, reason) ->
                                        do! burn scopeId table run.RunId next missed holding
                                        let! _ = endWithProof scope table run.RunId status reason

                                        return
                                            Error(
                                                FactTableWriteError.ofTransition {
                                                    FactTableRunTransitionError.RunId = run.RunId
                                                    Status = status
                                                }
                                            )
                                    | DelegateFenceHold.Holding fenced ->
                                        return! async {
                                            let written = FactTableSnapshot.ofRows table next rows
                                            let delivered = rows |> List.map (DelegateStoredRow.written run.RunId)

                                            let digestOf (held: DelegateStoredRow list) =
                                                FactTableSnapshot.periodDigest
                                                    (FactTableSnapshot.ofRows
                                                        table
                                                        next
                                                        (held |> List.map DelegateStoredRow.row))
                                                        .Rows

                                            // The commit's own chunks: the run's rows, and
                                            // the rows a carry-over brings with it.
                                            let chunks =
                                                FactTablePeriodLayout.chunk
                                                    next
                                                    DelegateStoredRow.period
                                                    digestOf
                                                    (carried @ delivered)

                                            let writtenPeriods = chunks |> List.collect (fun (_, _, entries) -> entries)

                                            // The periods of the ranges the commit
                                            // touched, after it.
                                            let periods = kept @ writtenPeriods |> List.sortBy (fun e -> e.From, e.To)

                                            let index =
                                                FactTablePeriodIndex.build
                                                    table.Id
                                                    (tables.IndexPrefix table.Id)
                                                    next
                                                    held
                                                    periods

                                            // Every period of a table, for a count the
                                            // tally cannot answer.
                                            let everyPeriod () = async {
                                                match current with
                                                | Some({
                                                           Image = DelegateImage.Indexed indexed
                                                       }) ->
                                                    return! tables.IndexedEntries(scopeId, table.Id, indexed, None)
                                                | _ -> return Ok held.Entries
                                            }

                                            // The table's subjects after the commit, from
                                            // the tally of the commit before it.
                                            let! before = async {
                                                match current with
                                                | Some({ Image = DelegateImage.Periods _ })
                                                | Some({ Image = DelegateImage.Indexed _ }) ->
                                                    match!
                                                        FactTableBlobIo.tryGet<DelegateSubjectTally>
                                                            storage
                                                            scopeId
                                                            (tables.TallyName table.Id)
                                                    with
                                                    | Error e -> return Error e
                                                    | Ok(Some tally) when tally.Sequence = sequence ->
                                                        return
                                                            Ok(
                                                                tally.Subjects
                                                                |> List.map (fun s -> s.Subject, s.Rows)
                                                                |> Map.ofList
                                                            )
                                                    // A tally a failed commit left, or none:
                                                    // counted again from the rows.
                                                    | Ok _ ->
                                                        match! everyPeriod () with
                                                        | Error e -> return Error e
                                                        | Ok entries ->
                                                            match! tables.PeriodRows(scopeId, table.Id, entries) with
                                                            | Error e -> return Error(FactTableStorageFailure e)
                                                            | Ok held ->
                                                                return
                                                                    Ok(
                                                                        held
                                                                        |> Array.map fst
                                                                        |> List.ofArray
                                                                        |> subjectsOf
                                                                    )
                                                | _ -> return Ok(subjectsOf (carried @ replaced))
                                            }

                                            match before, index with
                                            | Error e, _
                                            | _, Error e -> return Error e
                                            | Ok before, Ok index ->
                                                let subjects =
                                                    let less = subjectsOf replaced
                                                    let more = subjectsOf delivered

                                                    Set.union
                                                        (before |> Map.keys |> Set.ofSeq)
                                                        (more |> Map.keys |> Set.ofSeq)
                                                    |> Seq.choose (fun subject ->
                                                        let count (m: Map<string list, int>) =
                                                            m |> Map.tryFind subject |> Option.defaultValue 0

                                                        match count before - count less + count more with
                                                        | n when n > 0 -> Some { Subject = subject; Rows = n }
                                                        | _ -> None)
                                                    |> List.ofSeq

                                                // The run's reach: the table's after the
                                                // commit. Its comparable counts move by the
                                                // rows replaced and delivered; a table
                                                // carried over is counted whole.
                                                let comparable =
                                                    match current with
                                                    | Some({ Image = DelegateImage.Periods _ } as state)
                                                    | Some({ Image = DelegateImage.Indexed _ } as state) ->
                                                        let less = comparableOf table replaced
                                                        let more = comparableOf table delivered

                                                        table.Columns
                                                        |> List.map (fun column ->
                                                            let count (m: Map<string, int>) =
                                                                m |> Map.tryFind column.Metric |> Option.defaultValue 0

                                                            column.Metric,
                                                            count state.Run.ComparableByColumn - count less
                                                            + count more)
                                                        |> Map.ofList
                                                    | _ -> comparableOf table (carried @ delivered)

                                                let watermark: FactTableWatermark = {
                                                    TableId = table.Id
                                                    Sequence = next
                                                    CommittedAt = now ()
                                                    ContentDigest = index.Digest
                                                }

                                                let result: FactTableCommit = {
                                                    Watermark = watermark
                                                    RowCount = rows.Length
                                                    // The delegate writes no fact: the table
                                                    // IS the population, and only a quote
                                                    // mints one.
                                                    FactsWritten = 0
                                                    Change =
                                                        FactTableSnapshot.changes
                                                            table.Hierarchy
                                                            (current
                                                             |> Option.map (fun c ->
                                                                 FactTableSnapshot.ofRows
                                                                     table
                                                                     c.Run.Watermark.Sequence
                                                                     (replaced |> List.map DelegateStoredRow.row)))
                                                            written
                                                    BatchDigest = BatchAssertReceipt.empty.Digest
                                                }

                                                let ranges = index.Root.Ranges

                                                let reach: DelegateRun = {
                                                    TableId = table.Id
                                                    RunId = run.RunId
                                                    Watermark = watermark
                                                    RowCount = ranges |> List.sumBy _.RowCount
                                                    SubjectCount = subjects.Length
                                                    ComparableByColumn = comparable
                                                    PeriodFrom =
                                                        ranges
                                                        |> List.tryHead
                                                        |> Option.map (fun _ ->
                                                            ranges |> List.map _.Earliest |> List.min)
                                                    PeriodTo =
                                                        ranges
                                                        |> List.tryHead
                                                        |> Option.map (fun _ -> ranges |> List.map _.Latest |> List.max)
                                                }

                                                let landed = { Run = reach; Commit = result }
                                                let writers = carriedRuns |> Map.add reach.RunId reach

                                                let appendByRun = table.HistoryMode = FactTableHistoryMode.AppendByRun

                                                // What this attempt writes under its sequence:
                                                // deleted only once it is proved never to land.
                                                let wrote =
                                                    (chunks
                                                     |> List.map (fun (name, _, _) -> tables.ChunkName table.Id name))
                                                    @ FactTablePeriodIndex.written index
                                                    @ (if appendByRun then
                                                           [ tables.CommitName table.Id next ]
                                                       else
                                                           [])

                                                // The attempt is proved never to land: what it
                                                // wrote goes, and its sequence is burned.
                                                let dead () = async {
                                                    try
                                                        for name in wrote do
                                                            let! _ = storage.Delete(scopeId, name) // best-effort-write: a blob of an attempt that never lands is read by nothing
                                                            ()

                                                        do! burn scopeId table run.RunId next missed holding
                                                    with _ ->
                                                        ()
                                                }

                                                let rec put (writes: (string * string) list) = async {
                                                    match writes with
                                                    | [] -> return Ok()
                                                    | (name, text) :: rest ->
                                                        match!
                                                            storage.Upload(
                                                                scopeId,
                                                                name,
                                                                Text.Encoding.UTF8.GetBytes text
                                                            )
                                                        with
                                                        | Error e ->
                                                            return
                                                                Error(
                                                                    FactTableStorageFailure(
                                                                        sprintf "write of '%s' failed: %s" name e
                                                                    )
                                                                )
                                                        | Ok _ -> return! put rest
                                                }

                                                let blob (value: 'T) = FactTableBlobIo.serialize value

                                                // The chunks, (an append-by-run table) the
                                                // commit's record and the period index, then
                                                // the swap: the head moves, its index with
                                                // it, in one write.
                                                let writes = [
                                                    for name, held, _ in chunks do
                                                        let chunk: DelegateChunk = {
                                                            Runs =
                                                                held
                                                                |> List.choose _.WrittenBy
                                                                |> List.distinct
                                                                |> List.choose writers.TryFind
                                                            Rows =
                                                                held
                                                                |> List.sortBy (fun r ->
                                                                    r.Subject, r.Period.From, r.Period.To)
                                                        }

                                                        tables.ChunkName table.Id name, blob chunk

                                                    if appendByRun then
                                                        let record: DelegateCommitRecord = {
                                                            Run = reach
                                                            Replaced = replacing
                                                            Written = writtenPeriods
                                                            Base = Some sequence
                                                        }

                                                        tables.CommitName table.Id next, blob record

                                                    for name, part in index.Parts do
                                                        name, blob part

                                                    index.RootName, blob index.Root
                                                ]

                                                let headOf () : DelegatePeriodHead = {
                                                    Current = landed
                                                    Periods = None
                                                    Index = Some index.RootName
                                                    Stamp = nonce ()
                                                    SettledFrom = settledFrom
                                                }

                                                let headName = tables.PeriodHeadName table.Id

                                                let state: DelegateTableState = {
                                                    Run = reach
                                                    Image =
                                                        DelegateImage.Indexed {
                                                            Root = index.RootName
                                                            Digest = index.Digest
                                                            Undone = []
                                                        }
                                                }

                                                // The landing call's own part, once the run is settled: the
                                                // tally of the commit, kept once it is current (a tally of
                                                // another sequence is counted again by the next commit), and
                                                // what the head no longer names that only this call knows: a
                                                // replace table's chunks of the periods replaced, and a table
                                                // carried over from the earlier layout. A refused delete leaves
                                                // bytes nothing reads.
                                                let landing = async {
                                                    try
                                                        tables.Remember(scopeId, index)

                                                        let! _ =
                                                            FactTableBlobIo.put
                                                                storage
                                                                scopeId
                                                                (tables.TallyName table.Id)
                                                                { Sequence = next; Subjects = subjects } // best-effort-write: a tally left at the commit before is counted again from the rows

                                                        let! gone =
                                                            match current with
                                                            | _ when appendByRun -> async.Return []
                                                            | Some({ Image = DelegateImage.Periods _ })
                                                            | Some({ Image = DelegateImage.Indexed _ }) ->
                                                                index.Unnamed
                                                                |> List.map (tables.ChunkName table.Id)
                                                                |> async.Return
                                                            | Some _ -> async {
                                                                let! images =
                                                                    storage.List(scopeId, tables.RowsPrefix table.Id)

                                                                return images @ [ tables.HeadName table.Id ]
                                                              }
                                                            | None -> async.Return []

                                                        for name in gone do
                                                            let! _ = storage.Delete(scopeId, name) // best-effort-write: what the head no longer names is read by nothing
                                                            ()
                                                    with _ ->
                                                        ()
                                                }

                                                let settleLanding () =
                                                    settle
                                                        scope
                                                        table
                                                        landed
                                                        (DelegateSettleRefresh.Landing(
                                                            state,
                                                            (if missed then None else options.Slice)
                                                        ))
                                                        (fun still ->
                                                            if not still then
                                                                markMissed scopeId table
                                                            elif missed then
                                                                clearMissed scopeId table run.RunId next marked holding
                                                            else
                                                                async.Return())
                                                        landing
                                                        (Some(
                                                            held.Root
                                                            |> Option.map (fun (_, root) -> root.Retired)
                                                            |> Option.defaultValue []
                                                        ))
                                                        (Some known)

                                                // Another attempt of the run landed, at another sequence.
                                                let settleOther (other: DelegateTableCommit) =
                                                    settle
                                                        scope
                                                        table
                                                        other
                                                        DelegateSettleRefresh.Everything
                                                        (fun still ->
                                                            if still then async.Return() else markMissed scopeId table)
                                                        (async.Return())
                                                        None
                                                        None

                                                let rec issue (count: int) (fence: ETagCondition option) = async {
                                                    let! swapped = async {
                                                        try
                                                            return!
                                                                DelegateTagged.put
                                                                    storage
                                                                    scopeId
                                                                    headName
                                                                    (headOf ())
                                                                    headOver
                                                        with ex ->
                                                            return Error(FactTableStorageFailure ex.Message)
                                                    }

                                                    match swapped with
                                                    | Ok(DelegateTagged.Landed _) -> return! settleLanding ()
                                                    | _ -> return! classify count fence
                                                }

                                                // A head write answered as refused or failed may still have
                                                // been applied, or may be applied later: the head is read, and
                                                // only a proof that the attempt can never land deletes anything.
                                                and classify (count: int) (fence: ETagCondition option) = async {
                                                    // Issued again only over the head it read, and only once the
                                                    // fence renewal that says so has landed.
                                                    let again () = async {
                                                        if headOver.IsNone then
                                                            return
                                                                unknown
                                                                    run.RunId
                                                                    next
                                                                    "a store without conditional writes cannot guard the head write issued again"
                                                        elif count >= DelegateTagged.Attempts then
                                                            return unknown run.RunId next "the head did not move"
                                                        else
                                                            match!
                                                                renewFence scopeId run.RunId call (count + 1) next fence
                                                            with
                                                            | Some renewed -> return! issue (count + 1) renewed
                                                            | None ->
                                                                return
                                                                    unknown
                                                                        run.RunId
                                                                        next
                                                                        "the run's fence could not be renewed"
                                                    }

                                                    let! found = async {
                                                        try
                                                            return!
                                                                DelegateTagged.tryGet<DelegatePeriodHead>
                                                                    storage
                                                                    scopeId
                                                                    headName
                                                        with ex ->
                                                            return Error(FactTableStorageFailure ex.Message)
                                                    }

                                                    match found with
                                                    | Error e ->
                                                        return unknown run.RunId next (FactTableWriteError.describe e)
                                                    | Ok read ->
                                                        match read.Value with
                                                        | None ->
                                                            match headOver with
                                                            | Some IfAbsent -> return! again ()
                                                            | _ ->
                                                                return
                                                                    unknown
                                                                        run.RunId
                                                                        next
                                                                        "the table's head could not be read"
                                                        | Some head ->
                                                            let at = head.Current.Commit.Watermark.Sequence

                                                            if head.Current.Run.RunId = run.RunId && at = next then
                                                                return! settleLanding ()
                                                            elif head.Current.Run.RunId = run.RunId then
                                                                // Another call of the run landed: of one run's
                                                                // attempts, one lands.
                                                                do! dead ()
                                                                return! settleOther head.Current
                                                            elif at <= run.BaseSequence then
                                                                if read.Over = headOver then
                                                                    return! again ()
                                                                else
                                                                    // Written again at the base, by the re-stamp of
                                                                    // an end: this attempt never landed, and is not
                                                                    // issued again over the end.
                                                                    do! dead ()

                                                                    return
                                                                        Error(
                                                                            FactTableStorageFailure(
                                                                                sprintf
                                                                                    "the head of table '%s' was written again at sequence %d, the base of run %s, while the run committed (an end re-stamps it); nothing landed: run the commit again, or read the run's end"
                                                                                    table.Id
                                                                                    at
                                                                                    run.RunId
                                                                            )
                                                                        )
                                                            else
                                                                let! stored = async {
                                                                    try
                                                                        return! recordOver scopeId run.RunId
                                                                    with ex ->
                                                                        return Error(FactTableStorageFailure ex.Message)
                                                                }

                                                                match stored with
                                                                | Error e ->
                                                                    return
                                                                        unknown
                                                                            run.RunId
                                                                            next
                                                                            (FactTableWriteError.describe e)
                                                                | Ok recorded ->
                                                                    match recorded.Value with
                                                                    | None ->
                                                                        return
                                                                            unknown
                                                                                run.RunId
                                                                                next
                                                                                "the run's record could not be read"
                                                                    | Some record ->
                                                                        match record.Status with
                                                                        // This attempt landed, and was settled and
                                                                        // superseded since.
                                                                        | FactTableRunStatus.Committed c when
                                                                            c.Watermark.Sequence = next
                                                                            ->
                                                                            return Ok c
                                                                        // Another attempt of the run landed.
                                                                        | FactTableRunStatus.Committed c ->
                                                                            do! dead ()
                                                                            return Ok c
                                                                        | FactTableRunStatus.Open when
                                                                            covers head run.BaseSequence
                                                                            ->
                                                                            do! dead ()

                                                                            return!
                                                                                reject
                                                                                    scope
                                                                                    table
                                                                                    opened
                                                                                    (FactTableCommitConflict(
                                                                                        run.RunId,
                                                                                        run.BaseSequence,
                                                                                        at
                                                                                    ))
                                                                        | FactTableRunStatus.Rejected _
                                                                        | FactTableRunStatus.Abandoned _ when
                                                                            covers head run.BaseSequence
                                                                            ->
                                                                            do! dead ()

                                                                            return
                                                                                Error(
                                                                                    FactTableWriteError.ofTransition {
                                                                                        FactTableRunTransitionError.RunId =
                                                                                            run.RunId
                                                                                        Status =
                                                                                            FactTableRun.statusName
                                                                                                record.Status
                                                                                    }
                                                                                )
                                                                        | _ ->
                                                                            return
                                                                                unknown
                                                                                    run.RunId
                                                                                    next
                                                                                    "a host of an earlier release wrote the table's head since the run's base"
                                                }

                                                let! uploaded = async {
                                                    try
                                                        return! put writes
                                                    with ex ->
                                                        return Error(FactTableStorageFailure ex.Message)
                                                }

                                                match uploaded with
                                                // Written before any head write was issued: the attempt can
                                                // never land.
                                                | Error e ->
                                                    do! dead ()
                                                    return Error e
                                                | Ok() -> return! issue 1 fenced
                                        }
    }

    interface IFactTableWriter with

        member _.OpenRun(scope: ResolvedScope, tableId, ?provenance, ?options) = async {
            let scopeId = scope.ScopeId

            if not (isDelegated tableId) then
                match inner with
                | Some w -> return! w.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)
                | None ->
                    match registrations.TryGetTable tableId with
                    | None -> return Error(FactTableUndeclared tableId)
                    | Some _ -> return passOn tableId
            else
                match registrations.TryGetTable tableId with
                | None -> return Error(FactTableUndeclared tableId)
                | Some table ->
                    match FactTableRunOptions.normalise (defaultArg options FactTableRunOptions.none) with
                    | Error reason -> return Error(FactTableRunOptionsRefused(table.Id, reason))
                    | Ok declared ->
                        let runId = Guid.NewGuid().ToString("N")
                        let openedAt = now ()

                        match!
                            FactTableRunClaim.acquire
                                storage
                                scopeId
                                (tables.ClaimName table.Id)
                                table
                                openedAt
                                (loadRun scopeId)
                                runId
                        with
                        | Error e -> return Error e
                        | Ok() ->
                            // The head is read once at open, under the claim,
                            // for the slice check and the base sequence both.
                            let! opened = async {
                                match! tables.State(scopeId, tableId) with
                                | Error e -> return Error e
                                | Ok state ->
                                    // Every row a delegated table holds names the
                                    // run that wrote it. A run with a period slice
                                    // leaves every row outside its slice in place
                                    // under that row's own run, so a slice over an
                                    // image stored before rows were attributed is
                                    // refused, and the claim given up: carried
                                    // over, those rows could name no writer.
                                    let! carried = async {
                                        match declared.Slice, state with
                                        | Some slice, Some({ Image = DelegateImage.Whole } as s) ->
                                            match!
                                                unattributedCarried scopeId tableId s.Run.Watermark.Sequence slice
                                            with
                                            | Error e -> return Error e
                                            | Ok [] -> return Ok()
                                            | Ok unattributed ->
                                                return
                                                    Error(
                                                        FactTableRunOptionsRefused(
                                                            table.Id,
                                                            unattributedRefusal unattributed
                                                        )
                                                    )
                                        | _ -> return Ok()
                                    }

                                    match carried with
                                    | Error e -> return Error e
                                    | Ok() ->
                                        // What the run declared rides its record
                                        //, so every row it carries is
                                        // minted under its inputs and method.
                                        let run =
                                            FactTableRun.opened
                                                table.Id
                                                runId
                                                table.SchemaVersion
                                                openedAt
                                                (state |> Option.map _.Run.Watermark.Sequence |> Option.defaultValue 0L)
                                                (FactTableRunOptions.toRun declared)

                                        // The provenance first, as the default writer keeps it:
                                        // a run whose record exists never lacks it.
                                        match!
                                            FactTableRunProvenance.keep
                                                storage
                                                scopeId
                                                (tables.ProvenanceName run.RunId)
                                                (defaultArg provenance ComputedRun)
                                        with
                                        | Error e -> return Error e
                                        | Ok() ->
                                            // The method also beside it, where a
                                            // replica of an earlier release looks
                                            // for it when it mints the run's rows
                                            // during a rolling upgrade.
                                            let! kept =
                                                match declared.Method with
                                                | None -> async { return Ok() }
                                                | Some method ->
                                                    FactTableBlobIo.put
                                                        storage
                                                        scopeId
                                                        (tables.MethodName run.RunId)
                                                        method

                                            match kept with
                                            | Error e -> return Error e
                                            | Ok() ->
                                                match! putRecord scopeId run with
                                                | Error e -> return Error e
                                                | Ok() -> return Ok run
                            }

                            match opened with
                            | Ok run -> return Ok run
                            | Error e ->
                                do! FactTableRunClaim.release storage scopeId (tables.ClaimName table.Id) runId
                                return Error e
        }

        member _.WriteRows(scope: ResolvedScope, runId, rows) = async {
            let scopeId = scope.ScopeId

            match! recordOver scopeId runId with
            | Error e -> return Error e
            | Ok read ->
                match read.Value with
                | None ->
                    match inner with
                    | Some w -> return! w.WriteRows(scope, runId, rows)
                    | None -> return Error(FactTableRunUnknown runId)
                | Some run ->
                    match FactTableRun.tryOpen run with
                    | Error refused -> return Error(FactTableWriteError.ofTransition refused)
                    | Ok opened ->
                        if List.isEmpty rows then
                            return Ok run
                        else
                            match!
                                FactTableBlobIo.put storage scopeId (tables.StagedName runId run.StagedRows) rows
                            with
                            | Error e -> return Error e
                            | Ok() ->
                                let staged = FactTableRun.stage rows.Length opened

                                // Over the record as read: a run ended meanwhile
                                // is never reopened by its staged count.
                                match!
                                    DelegateTagged.put storage scopeId (tables.RecordName runId) staged read.Over
                                with
                                | Error e -> return Error e
                                | Ok(DelegateTagged.Landed _) -> return Ok staged
                                | Ok DelegateTagged.Moved ->
                                    return
                                        Error(
                                            FactTableStorageFailure(
                                                sprintf
                                                    "the record of run %s moved while its rows were staged; read the run before staging the batch again"
                                                    runId
                                            )
                                        )
        }

        member _.Commit(scope: ResolvedScope, runId) = async {
            let scopeId = scope.ScopeId

            // Read with its etag: the landing call's record write is made
            // over this read.
            match! recordOver scopeId runId with
            | Error e -> return Error e
            | Ok({ Value = None }) ->
                match inner with
                | Some w -> return! w.Commit(scope, runId)
                | None -> return Error(FactTableRunUnknown runId)
            | Ok({ Value = Some run } as known) ->
                match FactTableRun.tryOpen run, registrations.TryGetTable run.TableId with
                // Ended: completed, and a committed run answers its commit.
                | Error refused, Some table when isDelegated table.Id ->
                    do! complete scopeId table run

                    match run.Status with
                    | FactTableRunStatus.Committed c -> return Ok c
                    | _ -> return Error(FactTableWriteError.ofTransition refused)
                | Error refused, _ -> return Error(FactTableWriteError.ofTransition refused)
                | Ok _, None -> return Error(FactTableUndeclared run.TableId)
                | Ok opened, Some table ->
                    if not (isDelegated table.Id) then
                        return passOn table.Id
                    else
                        return! commit scope opened known table
        }

        member _.Abandon(scope: ResolvedScope, runId, reason) = async {
            let scopeId = scope.ScopeId

            match! loadRun scopeId runId with
            | Error e -> return Error e
            | Ok None ->
                match inner with
                | Some w -> return! w.Abandon(scope, runId, reason)
                | None -> return Error(FactTableRunUnknown runId)
            | Ok(Some run) ->
                match FactTableRun.tryOpen run with
                | Error refused ->
                    match registrations.TryGetTable run.TableId with
                    | Some table when isDelegated table.Id -> do! complete scopeId table run
                    | _ -> ()

                    return Error(FactTableWriteError.ofTransition refused)
                | Ok opened ->
                    match registrations.TryGetTable run.TableId with
                    | None ->
                        let closed = FactTableRun.abandon reason opened

                        match! putRecord scopeId closed with
                        | Error e -> return Error e
                        | Ok() ->
                            do! endRun scopeId closed
                            return Ok closed
                    | Some table ->
                        let refusal (record: FactTableRunRecord) =
                            Error(
                                FactTableWriteError.ofTransition {
                                    FactTableRunTransitionError.RunId = runId
                                    Status = FactTableRun.statusName record.Status
                                }
                            )

                        // Ended only once no call of the run can move the head.
                        match! endWithProof scope table runId "Abandoned" reason with
                        | Error e -> return Error e
                        | Ok(DelegateEnd.Ended({
                                                   Status = FactTableRunStatus.Abandoned _
                                               } as closed)) -> return Ok closed
                        | Ok(DelegateEnd.Ended other) -> return refusal other
                        | Ok(DelegateEnd.Committed commit) ->
                            return
                                refusal {
                                    run with
                                        Status = FactTableRunStatus.Committed commit
                                }
                        | Ok(DelegateEnd.Unknown why) ->
                            return
                                Error(
                                    FactTableStorageFailure(
                                        sprintf
                                            "run %s is not abandoned: whether a commit of it can still land is not known (%s); abandon it again, or commit it, and read the answer"
                                            runId
                                            why
                                    )
                                )
        }

        member _.Runs(scope: ResolvedScope, tableId) = async {
            let scopeId = scope.ScopeId

            if not (isDelegated tableId) then
                match inner with
                | Some w -> return! w.Runs(scope, tableId)
                | None ->
                    match registrations.TryGetTable tableId with
                    | None -> return Error(FactTableUndeclared tableId)
                    | Some _ -> return passOn tableId
            else
                let! runs = FactTableLatestRun.ledger storage scopeId tables.RecordsPrefix

                return
                    runs
                    |> Result.map (List.filter (fun r -> r.TableId = tableId) >> FactTableLatestRun.newestFirst)
        }

        member _.Status(scope: ResolvedScope, tableId) = async {
            let scopeId = scope.ScopeId

            if not (isDelegated tableId) then
                match inner with
                | Some w -> return! w.Status(scope, tableId)
                | None ->
                    match registrations.TryGetTable tableId with
                    | None -> return Error(FactTableUndeclared tableId)
                    | Some _ -> return passOn tableId
            else
                match registrations.TryGetTable tableId with
                | None -> return Error(FactTableUndeclared tableId)
                | Some table ->
                    match! tables.Committed(scopeId, tableId) with
                    | Error e -> return Error e
                    | Ok head ->
                        match!
                            FactTableLatestRun.read
                                storage
                                scopeId
                                tables.Root
                                tables.RecordsPrefix
                                tables.RecordName
                                tableId
                        with
                        | Error e -> return Error e
                        | Ok latest ->
                            let at = now ()
                            let lastCommit = head |> Option.map _.Commit

                            return
                                Ok {
                                    TableId = table.Id
                                    Freshness =
                                        FactTableFreshness.derive
                                            table.RefreshCadence
                                            at
                                            (lastCommit |> Option.map _.Watermark.CommittedAt)
                                    LastCommit = lastCommit
                                    LatestRun = latest
                                    LatestRunOutcome = latest |> Option.map (FactTableRun.outcome table at)
                                }
        }

    interface IFactTableOrphanSweep with

        // The delegate layout, then the writer it hands every other table to.
        member _.SweepOrphans(scope: ResolvedScope) = async {
            let scopeId = scope.ScopeId
            let! own = sweepOrphans scopeId

            match inner with
            | None -> return Ok own
            | Some w ->
                match! FactTableOrphanSweep.sweep w scope with
                | Error e -> return Error e
                | Ok passed -> return Ok(FactTableOrphanSweepReport.combine own passed)
        }

    interface IFactTableRunObservation with

        // A delegated table's run and run history from this layout; every
        // other table's from the writer it is handed to, as `Runs` answers it.
        member _.Observe(scope: ResolvedScope, tableId, runId) =
            if not (isDelegated tableId) then
                handedOn tableId (fun w -> FactTableRunObservation.observe w scope tableId runId)
            else
                FactTableRunObservation.read
                    storage
                    scope.ScopeId
                    tables.Root
                    tables.RecordsPrefix
                    tables.RecordName
                    tableId
                    runId

        member _.RunKeys(scope: ResolvedScope, tableId) =
            if not (isDelegated tableId) then
                handedOn tableId (fun w -> FactTableRunObservation.keys w scope tableId)
            else
                FactTableRunIndex.keys storage scope.ScopeId tables.Root tables.RecordsPrefix tableId

        member _.RunRecords(scope: ResolvedScope, tableId, runIds) =
            if not (isDelegated tableId) then
                handedOn tableId (fun w -> FactTableRunObservation.records w scope tableId runIds)
            else
                FactTableRunIndex.records storage scope.ScopeId tables.RecordName tableId runIds

/// Construction for the delegate pieces. The table store is internal, so a
/// deployment builds the decorator and the writer here, over ONE blob store
/// they share.
module DelegatedFactStore =

    /// The decorator over `inner`, reading delegated tables held in
    /// `storage`.
    let create
        (inner: IFactStore)
        (storage: IBlobStorage)
        (delegates: DelegateFact list)
        (registry: IMetricRegistry option)
        (clock: unit -> DateTime)
        : DelegatedFactStore =
        DelegatedFactStore(inner, DelegateTableStore storage, delegates, registry, clock)

    /// The writer holding delegated tables in `storage`, handing every other
    /// table to `inner`. `store` resolves the composed fact store at commit
    /// time for the refresh (`None` skips the refresh — the read path still
    /// never serves a stale head).
    let writer
        (inner: IFactTableWriter option)
        (storage: IBlobStorage)
        (events: IEventStore)
        (tables: IFactTableRegistry)
        (registry: IMetricRegistry option)
        (delegates: DelegateFact list)
        (store: unit -> IFactStore option)
        (clock: unit -> DateTime)
        : IFactTableWriter =
        DelegateTableWriter(inner, DelegateTableStore storage, events, tables, registry, delegates, store, clock)
        :> IFactTableWriter