# Phase 1225 — a model line names the current promoted artifact

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** Every refit is a new artifact, because its composite key carries the vintage it read, so anything
that named an artifact had to be edited on every refit. A **model line** is a stable name in a scope that resolves
to the artifact currently promoted onto it, with the append-only history of every promotion. `ToolUp.Platform.Server`
(the Infra part) ships the line, its store seam and two stores.

**What breaks.** Nothing. `IModelLineStore`, its two stores, `ModelLine`, `ModelLines` and their records and unions
are new; no existing type gains a field or a case, no existing interface gains a member, and nothing is composed by
default. A deployment that constructs no line is unchanged.

## The line

| Member | Holds |
|---|---|
| `ScopeId`, `Name` | where the line lives and what it is called: ASCII letters, digits, `.`, `_` and `-`, at most 128 characters (`ModelLine.nameProblem`), because `@` and `:` separate fields where a line is cited |
| `History` | every entry, oldest first: `Sequence`, `Kind` (`promoted` or `vacated`), `ArtifactKey`, `AuthorKind` / `AuthorId` / `Channel` (as the transition seam records an author), `Reason`, `RecordedAt` |

The current artifact is the last entry when it is a promotion. "Which artifact did line N name at T" is the last
entry recorded at or before T (`ModelLine.resolveAt`), so a resolution changes only when an entry is recorded.

## Promoting, rolling back, retiring

```fsharp skip=fragment
let deps = { Registry = registry; Lines = BlobModelLineStore(dataObjects); Audit = audit; Now = clock }

ModelLines.promote deps scopeId grant {
    Line = "sales-forecast"
    ArtifactKey = artifact.CompositeKey.Hash
    Author = ModelTransitionAuthor.PolicyVerdict "refresh-policy"
    Reason = Some "refit on the new vintage"
}

ModelLines.resolve deps scopeId "sales-forecast" asOf   // Resolved(line, asOf, artifactKey, promotion)
```

- **A promotion needs an `Approved` artifact,** and the author's grant (resolved by the caller, exactly as for
  `ModelTransition.invoke`) must admit `Approved`. Refused, by name: an invalid name, an unknown artifact, an
  artifact that is not approved, an artifact already current, an insufficient grant.
- **A promotion retires nothing.** The displaced artifact stays `Approved`, so a **rollback** is a promotion of an
  earlier artifact, recorded like any other.
- **`ModelLines.retire`** drives the transition seam to `Retired` for the current artifact and records a vacancy; the
  line then resolves to `NoCurrentArtifact` with `Vacated`. A current artifact retired by another route is stated as
  `RetiredOutsideLine` at resolution, never handed out.

## The stores

`BlobModelLineStore` keeps each line as one `StrictlyVersioned` data object whose every version carries the whole
history, appended through `ConditionalDataObjectStore.saveIfVersion`. `InMemoryModelLineStore` is process-local. An
append states the history length it read; a stale one is refused as `HistoryMoved` with nothing written, and
`ModelLines` re-reads and judges again. A second store implementation binds `IModelLineStoreContract`.

## Not in this phase

- **The forecast tool takes a line, and its certificate names the line, the resolved artifact and the as-of:**
  phase 1222, which introduces the tool. `ModelLines.resolve` is what it calls.
- **The promotion policy's incumbent** is still the most recently registered approved artifact of the same spec. A
  policy's auto-promotion retires the incumbent, which a line deliberately does not, so the two rules answer different
  questions until a policy promotes onto a line: phase 1227.
