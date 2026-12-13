# Phase 1227 — a model line refreshes itself by declared rules

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A model fitted once goes stale as facts arrive. A **refresh policy** declares, per model line,
how the line keeps up: the fact-slice vintages that trigger a refit, the spec refitted, the window it reads, how
often it may refit, the **bands** inside which a refit is promoted onto the line without a person, and how old the
line's data may grow. Outside the bands a refit waits for a person and nothing anyone can see moves. Rollback is a
promotion of the earlier artifact onto the line, which a promotion never retires.

The bands are tolerances of an ordinary promotion policy, so the judgment, the transition seam, the stored
decision and the audit rows are the ones a promotion policy already has. What is new is that a promotion policy
may be **bound to a model line**, and that the evaluation harness can **compare a candidate with the artifact it
would replace**.

## What breaks

- **`FactsComposeOptions` gains a field**, `ModelLineRefresh: ModelLineRefreshDeclaration option`. A root built
  from `FactsComposeOptions.defaults` with `with` changes nothing; one that writes the whole record adds
  `ModelLineRefresh = None`.
- **`PromotionPolicy` gains `Line` and `DeclaredBy`**, both `None` in `PromotionPolicy.create`. A policy built
  from `create` changes nothing.
- **`PromotionPolicyDeps` gains `Lines: IModelLineStore option`.** A literal adds `Lines = None`.
- **`PromotionDecision` gains `Line` and `DeclaredBy`**, read as `None` from a decision stored before this
  phase.
- **`PromotionMetricSource` gains a case**, `ShadowComparison`. A match over the union adds it.
- **`FactSliceVintageJob.job` and `FactSliceVintageJob.hostedService` take a `minted` hook**, told of each
  version the job mints (the hosted service's is handed the scheduler and the logger the job runs with). A caller
  with nothing to tell passes `fun _ _ _ -> async.Return()` (and `fun _ _ _ _ _ -> async.Return()` for the hosted
  service).

## A promotion policy bound to a line

A policy with `Line = Some name` governs **only** the artifacts registered as that line's candidates (annotated
`PromotionPolicy.LineAnnotation`). Against such a candidate:

- the incumbent is **the artifact the line names now**, not the most recently approved artifact of the same spec;
- a promotion approves the candidate through the transition seam and promotes it onto the line, authored by the
  policy, with an entry reason naming the policy, its version and who declared it. **The displaced artifact stays
  approved**, so rollback stays one act;
- a line with no current artifact, a candidate of another spec than the line's current artifact, and a policy
  naming nobody in `DeclaredBy` are each **queued**: the first promotion, a re-specification and an unattributed
  rule are a person's.

A line's candidate that no line policy governs is queued; it never falls through to a policy with no line. A
policy with no line keeps the spec-hash rule exactly as before: its incumbent is the most recently registered
approved artifact of the same spec, and a promotion retires it.

## The shadow comparison

`ShadowComparisons.compare` evaluates a candidate and an incumbent on one holdout through the evaluation runner
and stores, by the candidate's key:

| Member | Holds |
|---|---|
| `Candidate`, `Incumbent` | each one's holdout metrics, and its fit diagnostics as `diagnostic.<name>` |
| `Movements` | how far each holdout row's prediction moved, per predicted column |
| `Stability` | the movement as `stability.maxShift`, `stability.meanShift` and `stability.maxRelativeShift` |

A policy reads it with `Source = PromotionMetricSource.ShadowComparison`: the candidate's metrics and the
stability report are judged against the incumbent's metrics. A comparison against another artifact than the
incumbent is stale, and queues. The runner's scorer must score a candidate that is not yet approved
(`ModelScorePolicy.permissive`).

## Declaring a refresh policy

```fsharp skip=fragment
let refresh = {
    ModelLineRefreshPolicy.create "demand" "demand-refresh" "demand-slice" {
        ProviderKind = ComputeFitModelProvider.Kind
        Spec = spec
        Seed = ComputeFitModelProvider.NoSeed
        Gates = []
    } with
        DeclaredBy = Some "owner-user-id"
        PromoteWhen = [
            { Metric = ShadowComparison.MaxRelativeShift; Direction = MetricDirection.LowerIsBetter; Comparator = PromotionComparator.AtMost 0.05 }
            { Metric = "rmse"; Direction = MetricDirection.LowerIsBetter; Comparator = PromotionComparator.NoWorseThanIncumbentBy 0.5 }
        ]
        Grant = ModelLineRefreshPolicy.promotionGrant
        StalenessLimit = Some(TimeSpan.FromDays 45.0)
}

app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactSliceVintages = [ demandSlice ]
        ModelLineRefresh = Some { Policies = [ refresh ]; Deps = fun sp -> refreshDepsFrom sp }
}
```

| Field | Declares | Default |
|---|---|---|
| `DatasetId` | the fact-slice binding whose minted vintages trigger a refit | — |
| `Refit` | the provider, spec, seed and gates of every refit | — |
| `Window` | `Expanding` (the whole vintage) or `Sliding n` (its `n` most recent periods, refitted from scratch) | `Expanding` |
| `Cadence` | `EveryVintage`, or `AtMostEvery interval`, which defers a vintage arriving sooner after the last refit | `EveryVintage` |
| `PromoteWhen`, `RejectUnless` | the bands and the floor, as promotion tolerances | none: **promotes nothing** |
| `Grant` | what the rule may do; promotion needs `Approved` | none: judges and moves nothing |
| `DeclaredBy` | the person recorded on every promotion | none: **promotes nothing** |
| `StalenessLimit` | how old the line's data may grow before `ModelLineRefresh.freshness` states it stale | none |
| `Quality` | the battery's parameters (`ScaleShiftFactor`) | `VintageQuality.defaults` |
| `Version` | the rules' version; a new version refreshes a vintage again | `1` |

`FactsCompose.withOptions` refuses, naming `FactsComposeOptions.ModelLineRefresh`, a policy whose dataset no
`FactSliceVintages` binding in the same record materialises, an invalid line name, a line declared twice, a
sliding window of fewer than one period, a refit interval that is not positive and a scale-shift factor not above
1. `Deps` builds the refresh's substrate from the container: the registry **beneath** any registration observer,
the line store, the fit providers, the evaluation runner, the dataset and data-object stores, the audit log, the
compute budget guard (or `None`) and the clock.

## The loop

The slice job hands each version it **mints** to every policy watching its dataset, which enqueues the refresh job
(`ModelLineRefreshJob.HandlerName`, `_facts.model-line-refresh`, declared protected). An unchanged slice mints
nothing and triggers nothing. A deployment may also schedule the job on a cadence of its own with
`ModelLineRefreshJob.registrationFor`.

1. **A vintage already refreshed under the same rules** is answered from its stored record, and fits nothing.
2. **A line with no current artifact** is recorded as `NoIncumbent`; **a line whose artifact was fitted on this
   vintage** as `UpToDate`; **a refit inside the cadence's interval** as `Deferred`.
3. **The quality battery** runs over the vintage's rows. Each check is named and is structural or advisory:

   | Check | Kind | Finds |
   |---|---|---|
   | `shape` | structural | no period column, other than one target, rows with no period or no number |
   | `empty` | structural | no dated row |
   | `duplicate-period` | structural | two rows of one subject for one period |
   | `overlapping-period` | structural | a period beginning before the subject's previous one ends |
   | `missing-period` | advisory | a gap between a subject's periods |
   | `mixed-grain` | advisory | a period far longer or shorter than the vintage's usual one |
   | `coverage-gap` | advisory | a subject starting after the vintage's first period or ending before its latest |
   | `scale-shift` | advisory | a subject's latest value a declared factor away from the median of its earlier ones |

   A structural failure refuses the vintage (`VintageRefused`) and nothing is fitted.
4. **The refit** runs through the fit envelope on the window, charged to the compute budget where a guard is
   composed (`BudgetDenied` fits nothing), and is registered as the line's candidate. An expanding refit is a fresh
   fit on the vintage: the same composite key and the same artifact bytes. A refit failing a declared gate is
   recorded as `GateFailed` and not compared.
5. **The shadow comparison** runs on the vintage's periods after the last one the line's current artifact was
   fitted on. A vintage with no such period has no comparison, and the candidate is queued.
6. **The line's promotion policy** judges the candidate: `Promoted`, `Queued` or `Rejected`.

Every outcome is a `ModelLineRefreshRecord` (`ModelLineRefresh.history`), carrying the battery's checks, the
refit's input, the holdout, the comparison and the reason.

## Not in this phase

- **Forecasts kept for a line are superseded within it, and a rollback restores them:** phase 1222, which
  introduces the forecast tool that takes a line. No kept forecast names a line or an artifact before it.
- **Acting on a stale line** (suspension, an alert): phase 1228. This phase states staleness.
