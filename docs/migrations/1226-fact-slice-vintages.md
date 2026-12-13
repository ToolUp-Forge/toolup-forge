# Phase 1226 — fact-slice vintages

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A model fit reads a dataset version, and a deployment's data are increasingly facts. A
**fact-slice vintage** bridges the two: one metric over one subject branch and one period range, read
from `IFactStore` at an as-of rule, judged by the disclosure gate, and written to `IDatasetStore` as a
columnar version a fit can name. Its address is a pure function of what it holds, so an unchanged slice
writes nothing, a new or revised fact writes one new version that names what changed, and its
provenance labels follow the facts.

**What breaks.** `FactsComposeOptions` is a record and gains a field, `FactSliceVintages:
FactSliceVintageBinding list`. A consumer that builds the record from `FactsComposeOptions.defaults`
with `with` (the documented form) changes nothing. One that writes the whole record as a literal adds
the field:

```fsharp skip=fragment
{
    // …every field you already set…
    FactSliceVintages = []
}
```

Nothing else changes for a deployment that binds no slice: no job handler, no writer decoration.

The full description is in [`docs/platform/dataset-assembly.md`](../platform/dataset-assembly.md) under
"Fact-slice vintages".

## Binding a slice

```fsharp skip=fragment
let salesSlice: FactSliceVintageBinding = {
    DatasetId = "sales-by-store"
    Spec = {
        Metric = "sales"
        Subjects = SubjectBranch.ofHierarchy "retail"
        PeriodFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        PeriodTo = DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        Method = None
        AsOf = FactSliceAsOf.Current
    }
}

app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true
        FactSliceVintages = [ salesSlice ]
}
```

- **The job** (`FactSliceVintageJob.HandlerName`, `_facts.slice-vintage`) is registered with the composed
  scheduler at startup when a scheduler, a dataset store, the fact store and its gate are composed, and is
  declared protected.
- **The trigger.** Where a table writer is composed, a successful commit of a table that carries the
  binding's metric in the binding's hierarchy enqueues the job under the commit's resolved scope, as
  `FactSliceVintageJob.Actor`. A deployment may also schedule the job on a cadence with
  `FactSliceVintageJob.registrationFor` and a cron trigger: an unchanged slice costs a read, not a version.
- **Refusals.** A binding with no dataset, metric or hierarchy, an empty period range, or a dataset bound
  twice is refused by `FactsCompose.withOptions`, naming `FactsComposeOptions.FactSliceVintages`.

## What a vintage records

| Metadata key | Holds |
|---|---|
| `factSlice.address` | the digest the vintage is identified by |
| `factSlice.inputs` | the held fact ids, sorted |
| `factSlice.withheld`, `factSlice.withheldPolicies` | how many facts the gate withheld, and the policies, never the ids |
| `factSlice.change` | what changed since the previous version: added, removed, revised (`old>new`) |
| `factSlice.spec`, `factSlice.asOf`, `factSlice.readAt` | the slice as the address reads it, and when it was read |

A partial vintage carries the label `fact-slice:partial`; a `Restricted` fact the gate admitted carries
`fact-disclosure:restricted:<policy>`. A fit's composite key names the vintage's version, so the fit's
provenance reaches the labels through the store.
