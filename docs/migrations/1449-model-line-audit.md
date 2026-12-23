# A model line's changes reach the audit log

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core (`ModelLineChangedPayload`, `ModelLineAuditEvent`) and
ToolUp.Platform.Server (`ModelLineAudit`, `ModelLines.promoteByPolicy`). Rides the next release.

**Status:** additive. The new kind is a registration in the open audit-event registry, declared by the
platform beside `DataSourceQueried`; the closed `AuditEvent` union gains no case, and no existing member
changes.

**Affected:** an operator or a sink that watches the audit trail for changes to what a consumer resolves,
and a deployment composed with `AuditFailurePolicy.RefuseAction`.

## What changes

A model line's append-only history stays the store of record. Every act that changes a line now also
writes one `ModelLineChanged` audit row, after its entry lands, so the audit trail, where an operator looks
to see who changed what, shows it:

| Act | When |
|---|---|
| `promoted` | an artifact was promoted onto the line, by a person, a peer or a policy |
| `retired` | `ModelLines.retire` drove the current artifact to `Retired` through the transition seam and vacated the line |
| `vacated` | `ModelLines.retire` found the current artifact already retired by another route and recorded only the vacancy |

The payload names the scope and the line, the act, the artifact, the artifact the line named immediately
before the act (`PreviousArtifactKey`, `None` on a first promotion or onto a vacant line), the entry's
sequence, the author as the transition seam records it (kind, id and channel), and the reason. A promotion
a policy makes also names the policy (`PolicyId`) and who declared it (`DeclaredBy`); a promotion policy's
line promotions go through `ModelLines.promoteByPolicy`, which carries the declarer. The row is written
under the scope's audit stream and attributed to the system subject `ModelLine`.

A refused act writes no row: an artifact that is not approved, a promotion that changes nothing, an author
whose grant does not admit it, a retirement the seam refuses.

The row follows the composed `AuditFailurePolicy`, as the registry's own transition rows do. Under
`LogAndContinue` and `DegradeToFile` a row that cannot be written is counted and logged and the act
stands. Under `RefuseAction` the act is refused to its caller with `AuditWriteRefusedException`; its entry,
already appended, stays in the line's history, which remains the record.

A suspension by the line's monitor is not a change to the line: it records nothing in the line's history
and does not change what the line resolves to, so it writes no `ModelLineChanged` row.

## Consumer action

- Nothing is required. A deployment composed through `ServerApp` registers the kind with the platform's
  others, and a sink receives the rows as it receives any registered kind.
- To read a row as typed data, use `ModelLineAudit.tryRead` on an `AuditEvent`; the wire kind is
  `ModelLineAudit.ModelLineChangedKind` (`"ModelLineChanged"`).
- A promotion policy outside the SDK that promotes onto a line can call `ModelLines.promoteByPolicy` with
  the policy's declarer, so its rows name who declared it; `ModelLines.promote` with a `PolicyVerdict`
  author still writes the row, naming the policy and no declarer.
- A deployment that builds its own `AuditEventRegistry` adds
  `AuditEventFamily.registration ModelLineAudit.family` beside `DataSourceQueryAudit.family`.
