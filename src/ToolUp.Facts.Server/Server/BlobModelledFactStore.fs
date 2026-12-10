// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Text
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage

// ─── BlobModelledFactStore ───────────────────────────────────────────
//
// The default `IModelledFactStore`: each modelled fact is one immutable
// blob at `<scope>/_modelled_facts/{id}.json`, holding the specification's
// canonical `"modelled-fact"` document. The prefix is a SIBLING of the
// observed store's `_facts/`, never a child of it, so no listing the
// observed store takes reaches a modelled record, and this store lists only
// its own prefix.
//
// Over an in-memory `IBlobStorage` it is the in-memory store; over a durable
// backend it is durable. Stateless between calls (GP 12 rule 4): every read
// lists and reads the scope's records, so it is distributed-ready, and a
// read costs one download per record in scope — the store for a modest
// number of published outputs. `ToolUp.FactStores.Postgres` carries the
// indexed store behind the same seam.
//
// Where the backend offers create-only writes (`IConditionalBlobStorage`),
// a record is written only if absent, so two replicas racing to publish
// different records under one id cannot both succeed.

/// The blob-backed `IModelledFactStore` (see the file header). Construct
/// through `BlobModelledFactStore.create`.
type BlobModelledFactStore(storage: IBlobStorage, events: IEventStore, clock: unit -> DateTime) =

    let prefix = BlobModelledFactStore.Prefix
    let blobName (modelledFactId: string) = prefix + modelledFactId + ".json"
    let conditional = storage |> tryUnbox<IConditionalBlobStorage>

    let idOf (name: string) =
        name.Substring(prefix.Length, name.Length - prefix.Length - ".json".Length)

    // One record, read and verified: its kind, every rule, its id, and that
    // the id is the one its blob is named by. `Ok None` only when the blob
    // does not exist. A record the reader refuses, or another record than the
    // one the name holds, is the integrity fault naming the name's id; a
    // download that fails over a blob the store still holds is a storage fault.
    let readRecord (operation: string) (scopeId: string) (name: string) = async {
        match! storage.Download(scopeId, name) with
        | Ok bytes ->
            match ModelledFactPublish.read (Encoding.UTF8.GetString bytes) with
            | Ok fact when blobName fact.ModelledFactId = name -> return Ok(Some fact)
            | Ok fact ->
                return
                    Error(
                        FactStoreError.IntegrityFault(
                            idOf name,
                            FactIntegrity.misplaced (idOf name) fact.ModelledFactId
                        )
                    )
            | Error refusal -> return Error(FactStoreError.IntegrityFault(idOf name, refusal))
        | Error reason ->
            let! exists = storage.Exists(scopeId, name)

            return
                if exists then
                    Error(FactStoreError.StorageFault(operation, sprintf "%s could not be read: %s" name reason))
                else
                    Ok None
    }

    let readAll (operation: string) (scopeId: string) (names: string list) = async {
        let! reads = names |> List.map (readRecord operation scopeId) |> BlobFanOut.run

        return
            match
                reads
                |> Array.tryPick (fun r ->
                    match r with
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some fault -> Error fault
            | None ->
                Ok(
                    reads
                    |> Array.toList
                    |> List.map (function
                        | Ok f -> f
                        | Error _ -> None)
                )
    }

    // Write one record that was absent when the publish read. `Ok true` when
    // it was written, `Ok false` when an identical record got there first.
    let write (scopeId: string) (p: ModelledFactPublish.Prepared) : Async<Result<bool, FactStoreError>> = async {
        let name = blobName p.Fact.ModelledFactId
        let bytes = Encoding.UTF8.GetBytes p.Encoded

        let fault reason =
            Error(FactStoreError.StorageFault("publish", reason))

        match conditional with
        | Some c ->
            match! c.UploadWithETag(scopeId, name, bytes, IfAbsent) with
            | Ok _ -> return Ok true
            | Error(ConditionalWriteFailure message) ->
                return fault (sprintf "%s could not be written: %s" name message)
            | Error(ETagMismatch _) ->
                match! readRecord "publish" scopeId name with
                | Ok(Some stored) when ModelledFactPublish.sameAsStored p stored -> return Ok false
                | Ok _ -> return fault (sprintf "a concurrent publish stored a different record at %s" name)
                | Error read -> return Error read
        | None ->
            match! storage.Upload(scopeId, name, bytes) with
            | Ok _ -> return Ok true
            | Error reason -> return fault (sprintf "%s could not be written: %s" name reason)
    }

    /// The blob-name prefix every record lives under, in every scope: a
    /// sibling of the observed store's `_facts/`, never under it.
    static member Prefix = "_modelled_facts/"

    interface IModelledFactStore with

        member _.Publish(scope: ResolvedScope, facts: ModelledFact list) = async {
            let scopeId = scope.ScopeId

            match ModelledFactPublish.prepare facts with
            | Error refused -> return Error refused
            | Ok [] -> return Ok []
            | Ok prepared ->
                match! readAll "publish" scopeId (prepared |> List.map (fun p -> blobName p.Fact.ModelledFactId)) with
                | Error fault -> return Error fault
                | Ok stored ->
                    match ModelledFactPublish.reconcile (List.length facts) (List.zip prepared stored) with
                    | Error refused -> return Error refused
                    | Ok(toWrite, matched) ->
                        let rec writeEach (pending: ModelledFactPublish.Prepared list) written raced = async {
                            match pending with
                            | [] -> return Ok(List.rev written, raced)
                            | p :: rest ->
                                match! write scopeId p with
                                | Ok true -> return! writeEach rest (p.Fact :: written) raced
                                | Ok false -> return! writeEach rest written (raced + 1)
                                | Error fault -> return Error fault
                        }

                        match! writeEach toWrite [] 0 with
                        | Error fault -> return Error fault
                        | Ok(written, raced) ->
                            try
                                do!
                                    ModelledFactPublish.audit
                                        events
                                        scopeId
                                        (clock ())
                                        written
                                        (List.length matched + raced)

                                return Ok(ModelledFactPublish.answer prepared matched)
                            with ex ->
                                return Error(FactStoreError.StorageFault("publish audit", ex.Message))
        }

        member _.Get(scope: ResolvedScope, modelledFactId: string) = async {
            if not (ModelledFactPublish.isId modelledFactId) then
                return Ok None
            else
                return! readRecord "get" scope.ScopeId (blobName modelledFactId)
        }

        member _.Query(scope: ResolvedScope, query: ModelledFactQuery) = async {
            try
                let! names = storage.List(scope.ScopeId, prefix)

                match! readAll "query" scope.ScopeId names with
                | Error fault -> return Error fault
                | Ok facts ->
                    let admits = ModelledFactQuery.admits query

                    return Ok(facts |> List.choose id |> List.filter admits |> ModelledFactQuery.ordered)
            with ex ->
                return Error(FactStoreError.StorageFault("query", ex.Message))
        }

/// Construction for `BlobModelledFactStore`.
[<RequireQualifiedAccess>]
module BlobModelledFactStore =

    /// The store over `storage`, auditing into `events` under the
    /// `_modelled_facts` source module, with `DateTime.UtcNow` as the audit clock.
    let create (storage: IBlobStorage) (events: IEventStore) : IModelledFactStore =
        BlobModelledFactStore(storage, events, (fun () -> DateTime.UtcNow)) :> IModelledFactStore

    /// `create` with an explicit audit clock.
    let createWithClock (storage: IBlobStorage) (events: IEventStore) (clock: unit -> DateTime) : IModelledFactStore =
        BlobModelledFactStore(storage, events, clock) :> IModelledFactStore