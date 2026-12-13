# forge#1311: a population query discloses nothing about a withheld member

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Core (`PopulationJudgement`, `DisclosedPopulation`, and `PopulationDisclosure.existenceOnly`,
`judge`, `closesValues`, `ofJudgement`, `disclose`, `valueFilterRefusal` and `MagnitudesNotJudgedReason`, all new) and
ToolUp.Facts.Server (`JudgedPopulation`, with `read` and `disclose`, and `FactDisclosureGate.verdictFor`, new), the next release after 0.48.0.

**Affected:** a deployment that holds `Restricted` facts and serves them through `query_metric_population`, the answer
planner's population steps, the browse surface's ranked page or the coverage narrative. A consumer that calls
`IFactStore.QueryPopulation` itself and discloses the result is affected only if it adopts the new read.

**Breaking in behaviour.** Before, the disclosure gate judged only the members a population answer ranked. A value
threshold ran in the store before the gate, and the minimum, maximum and mean were withheld only when a withheld member
was among the ranked. A caller could therefore recover a withheld value by a binary search on `value_at_least` over a
one-subject filter, or read it as the minimum or maximum of a population whose withheld member ranked outside `top_k`.

## What changes

`JudgedPopulation.read store judge scope query` reads the query as asked without its value threshold. When that answer
does not hold every rankable member and the population has at most `PopulationQuery.MaxTopK` of them, it reads the
population whole; it then passes every rankable member to `judge`, once. Then:

| The matched population | Value threshold | Minimum, maximum, mean | `withheldCount` |
|---|---|---|---|
| no member withheld | applied exactly as before | as before | 0 |
| a member withheld | refused (`FactStoreError.Refused`, naming the reason) | withheld, with `MagnitudesWithheldReason` | over the whole population |
| more than `MaxTopK` rankable members | refused | withheld, with `MagnitudesNotJudgedReason` | over the ranking only |

A population of up to `MaxTopK` rankable members with none withheld answers exactly as before: the same ranking,
statistics and truncation. The
counts in the statistics (`FactCount`, `SubjectCount`, `ComparableCount`, `NonComparableCount`) and the period coverage are never withheld.

`query_metric_population` gains `withheldCountCovers` (`population` or `ranking`). The answer planner plans a refused
threshold as `PopulationNotOrderable` naming the reason. The browse surface's ranked page reports its own window's
withheld count, as before, and withholds the page's magnitudes when any member of the population is withheld. The
coverage narrative now records only the counts of a population, never its magnitudes.

Each judged member draws on a composed declassification budget once per read. A threshold read reuses the first read's
verdicts, so no member is charged or audited twice.

## What to change

A consumer that ranks a population and discloses it should read through the shared door instead of the store:

```fsharp
let judge (facts: Fact list) = gate.Check(scope, principal, surface, facts |> List.map _.FactId)

match! JudgedPopulation.read store judge scope query with
| Ok judged ->
    let disclosed = JudgedPopulation.disclose judged
    // disclosed.Disclosure: the visible members and the withheld count
    // disclosed.Stats: the statistics, magnitudes withheld where they must be
| Error(FactStoreError.Refused reason) -> // a value threshold refused, or an unorderable metric
| Error fault -> // a storage fault
```

`FactDisclosureGate.verdictFor verdicts` turns a gate's verdict map into the lookup the folds take. An id missing from
the map is denied, as it always was in the hand-written versions this replaces.

A test that asserted the coverage narrative's minimum, maximum or mean now finds `None`.
