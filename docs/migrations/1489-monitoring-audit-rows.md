# A model monitor's suspension and its clearing reach the audit log

> **Valid as of SDK 0.47.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Server (`ModelLineMonitoring`, `ModelLineMonitoringAudit`,
`ModelLineSuspendedPayload`, `ModelLineClearedPayload`, `ModelLineMonitoringAuditEvent`). Rides the next
release.

**Status:** breaking. `ModelLineMonitoring.record` and `ModelLineMonitoring.clear` each take the audit log as
a new second parameter. The two audit kinds are new registrations in the open audit-event registry; the
closed `AuditEvent` union gains no case.

**Affected:** code that calls `ModelLineMonitoring.record` or `ModelLineMonitoring.clear` directly (an
operator surface that clears a line's accuracy flag, for instance), an operator or a sink that watches the
audit trail, and a deployment that builds its own `AuditEventRegistry`.

## What changes

A model line's monitor can suspend the line from published use, and a person can clear that suspension.
Both acts change what the line answers, and both now write one audit row:

| Kind | Written when | Attributed to | Names |
|---|---|---|---|
| `ModelLineSuspended` | an assessment flags the line afresh: its rolling accuracy is outside the band and no flag was in force before it | the monitor, as the system subject `model-line-monitor` (`ModelLineAccuracy.Actor`, the principal its assessments run as) | the scope and line, the monitor, the assessment's record id, the artifact and promotion in force, the error, band and landed-pair count it read, and the instant |
| `ModelLineCleared` | a person clears the line's accuracy flag | the person, as a user subject | the scope and line, the person, the reason, the clearance's record id, and the instant |

A later assessment that finds the flag still in force writes no second row; a breach after a person's
clearance is a new suspension and writes a new row. A clearance refused for want of a person or a reason
writes no row. A line that is suspended because its data are stale writes no row: staleness is judged
against the clock at every read, so no act starts it.

Each row is written **before** the record it describes. A row the composed `AuditFailurePolicy` refuses
leaves the line unchanged: the assessment or the clearance is not stored, and the call answers `Error`
(the monitor's job retries the assessment). If the store fails after the row is written, the row's record id
finds nothing, and the call still answers `Error`. Under `LogAndContinue` and `DegradeToFile` a row that
cannot be written is counted and logged, and the act stands, as for every row.

## Consumer action

- A direct call of either function passes the composed audit log as the second argument, the one its
  forecasts already carry (`ModelForecastDeps.Audit`):
  `ModelLineMonitoring.clear dataObjects deps.Audit scopeId line person reason now`, and
  `ModelLineMonitoring.record dataObjects deps.Audit actor assessment`.
  `ModelLineAccuracy.assess` already passes it; a deployment that only runs the monitor job changes nothing.
- A deployment composed through `FactsCompose` registers the two kinds under `ToolUp.Facts`. One that builds
  its own `AuditEventRegistry` adds `AuditEventFamily.registration ModelLineMonitoringAudit.family`.
- To read a row as typed data, use `ModelLineMonitoringAudit.tryRead` on an `AuditEvent`; the wire kinds are
  `ModelLineMonitoringAudit.SuspendedKind` (`"ModelLineSuspended"`) and
  `ModelLineMonitoringAudit.ClearedKind` (`"ModelLineCleared"`).
