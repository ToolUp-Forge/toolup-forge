// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.Infra

// ─── FactStoreEvidenceSource (Phase 520 / 524 wiring) ─────────────────
//
// The concrete adapter that fills the Platform-side `IFactEvidenceSource`
// seam (Phase 524) from an `IFactStore` — the forge pattern: the interface
// lives in `ToolUp.Platform.Server`, the implementation in the companion.
// Composing it lets `ProvenanceGraph.createWithFacts` walk real fact
// nodes (evidence + input data objects + supersession) without
// `ToolUp.Platform.Server` ever depending on the `ToolUp.Facts` companion.

/// Projects an `IFactStore` onto the `IFactEvidenceSource` the provenance
/// graph reads. Scope-bounded (GP 4) — every read forwards the caller's
/// resolved scope to the store, and a store fault is raised as
/// `FactStoreFault`, never read as a missing fact.
type FactStoreEvidenceSource(store: IFactStore) =

    // A stored fact → the flattened evidence the provenance graph needs.
    // Disclosure / subject rendering reuse the shared renderers so the
    // provenance surface matches the audit trail exactly.
    let toEvidence (f: Fact) : FactEvidence = {
        FactId = f.FactId
        Subject = Fact.subjectRendering f.Subject
        Metric = f.Metric.Value
        Disclosure = Disclosure.toString f.Disclosure
        ResultRef = f.Evidence.ResultRef
        InputHashes = f.Evidence.InputHashes
        Supersedes = f.Supersedes
    }

    interface IFactEvidenceSource with
        member _.GetFact(scope: ResolvedScope, factId: string) : Async<FactEvidence option> = async {
            let! fact = store.Get(scope, factId) |> FactStoreResult.orRaiseAsync
            return fact |> Option.map toEvidence
        }

        member _.FactsForResult(scope: ResolvedScope, resultId: string) : Async<FactEvidence list> = async {
            // Include superseded facts: "what was computed from this result"
            // is a provenance question, so a since-corrected fact still
            // belongs in the chain.
            let! facts =
                store.Query(
                    scope,
                    {
                        FactQuery.all with
                            IncludeSuperseded = true
                    }
                )
                |> FactStoreResult.orRaiseAsync

            return
                facts
                |> List.filter (fun f -> f.Evidence.ResultRef = Some resultId)
                |> List.map toEvidence
        }

/// Construction for `FactStoreEvidenceSource`.
module FactStoreEvidenceSource =

    /// Adapt an `IFactStore` to the provenance graph's `IFactEvidenceSource`
    /// seam.
    let create (store: IFactStore) : IFactEvidenceSource =
        FactStoreEvidenceSource(store) :> IFactEvidenceSource

/// The `IFactLineageHeads` a door serving a narrative asks which cited facts
/// are superseded, over the store's existing supersession-chain read — the
/// head is the chain's last member, as the grounding gate reads it.
module internal FactLineageHeads =

    /// Read `store` for each fact's lineage head. A store fault is raised as
    /// `FactStoreFault`, never read as a current fact.
    let create (store: IFactStore) : ToolUp.Platform.Compose.IFactLineageHeads =
        { new ToolUp.Platform.Compose.IFactLineageHeads with
            member _.Superseded(scope, factIds) = async {
                let! heads =
                    factIds
                    |> List.distinct
                    |> List.map (fun factId -> async {
                        let! chain = store.QuerySupersessionChain(scope, factId) |> FactStoreResult.orRaiseAsync

                        match chain with
                        | [] -> return None
                        | chain when List.exists (fun (f: Fact) -> f.FactId = factId) chain ->
                            let head = List.last chain

                            return
                                if head.FactId = factId then
                                    None
                                else
                                    Some(factId, Some head.FactId)
                        | _ -> return None
                    })
                    |> Async.Sequential

                return heads |> Array.choose id |> Map.ofArray
            }
        }