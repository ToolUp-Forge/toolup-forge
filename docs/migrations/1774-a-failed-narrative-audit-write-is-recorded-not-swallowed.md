# Migration — Phase 1774: a failed narrative audit write is recorded, not swallowed

**Status:** breaking. Two cases of `GroundedNarrativeOutcome` (`ToolUp.Platform.Server`) each gain a last field.

**Affected:** code that builds, or matches by position, `GroundedNarrativePublished` or `GroundedNarrativeRefused`: a
deployment's own `IGroundedNarrativeRun`, a wrapper round the shipped one, a trigger, a test stub.

## What changes

- **`audit: Result<unit, string>`** is the last field of both cases. It is `Ok ()` when every audit row of the run was
  written, and otherwise `Error` with a sentence naming each missing row: the outcome row, and any repair round.
- **A lost row used to be silent.** The run discarded the failure, so a published narrative could exist with no audit
  record and nothing said so. Now the run also logs a Warning naming the run key, the narrative and the cause.
- **A failed, unfunded or over-budget outcome** keeps its shape and says in its `reason` that its row was not written.
- **`GroundedNarrativeOutcome.describe`** adds the missing rows. **`toJobResult`** maps a publication with a missing row
  to `SuccessWithWarning`, so the job's row, and a report subscription's, shows the warning. A refusal is still
  `PermanentFailure`.

A run whose audit row is lost still publishes.

## What to edit

The compiler names every site.

| Site | Edit |
|---|---|
| Positional pattern on `GroundedNarrativePublished` | Add `, _`, or match by name: `GroundedNarrativePublished(document = d)` |
| `GroundedNarrativeRefused offences` as a pattern | `GroundedNarrativeRefused(offences = offences)` |
| Either case constructed | Add `Ok()` as the last argument, or the failure your own run met |
| A pattern of `_` alone (`GroundedNarrativeRefused _`) | Nothing |

To refuse a run that has no complete audit record, read the field on the two cases that carry it. The other three have
no such field: a lost row is named at the end of `reason`, in brackets that close with `was not written)`, and a
reason that does not end so had its rows written.

```fsharp
open ToolUp.Platform.Compose

let hasCompleteRecord (outcome: GroundedNarrativeOutcome) : bool =
    match outcome with
    | GroundedNarrativePublished(audit = audit)
    | GroundedNarrativeRefused(audit = audit) -> Result.isOk audit
    | GroundedNarrativeFailed reason
    | GroundedNarrativeUnfunded reason
    | GroundedNarrativeOverBudget reason -> not (reason.EndsWith "was not written)")
```

## Verification

Run a grounded narrative over an event store whose `Write` answers `Error`: the narrative is published, the outcome's
`audit` is `Error`, and the log holds one Warning for each missing row.

## Rollback

Pin the previous release and undo the edits above. Nothing persisted changes shape.
