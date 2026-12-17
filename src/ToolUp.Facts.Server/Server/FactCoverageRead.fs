// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open Fuaran.Facts
open ToolUp.Platform

/// The periods a population read covers, read from what a store records
/// rather than from the population: the `PeriodFrom` and `PeriodTo` of the
/// summary `IFactStore.QueryPopulation` answers the same query with. A store
/// that records them offers it; a decorator of an `IFactStore` forwards it to
/// the store it decorates, so the read survives whatever a host composes
/// above that store.
type internal IFactCoverageRead =
    /// `Some` the covered range (`Some None` for an empty population), exactly
    /// as the population read would report it, when the store can answer
    /// without reading the population; `None` when it cannot, and the
    /// population read is the answer. Never a refusal: a query the population
    /// read refuses, or a read that fails, is answered `None`.
    abstract Coverage: ResolvedScope * PopulationQuery -> Async<(DateTime * DateTime) option option>

/// Reading the coverage through any store.
module internal FactCoverageRead =

    /// What `store` answers for `query`'s coverage: its own record where it
    /// offers one, and `None` (read the population) where it does not.
    let over (store: IFactStore) (scope: ResolvedScope) (query: PopulationQuery) =
        match store with
        | :? IFactCoverageRead as covered -> covered.Coverage(scope, query)
        | _ -> async.Return None