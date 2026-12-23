# forge#1257: a narrative run a tolerance trigger started can say what moved

> **Valid as of SDK 0.47.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server (`GroundedNarrativeRequest.Moves`, `GroundedNarrativeMove`,
`GroundedNarrativeMoveFact`), ToolUp.AI.Server (`GroundedNarrativeRun.movesInstruction`, `modelInput`, `overtaken`)
and ToolUp.Facts.Server (`GroundedNarrativeTrigger.movesOf`).

**Migration:** a `GroundedNarrativeRequest` record literal adds `Moves = []`; nothing else changes, and a run given no
moves builds its instruction byte for byte as before.

**Breaking for literals:** `GroundedNarrativeRequest` gains `Moves`, so a literal of it adds the field.

**Affected:** an application that calls `IGroundedNarrativeRun.Run` itself, or implements it as a test double that
builds requests.

## The change

```diff
 run.Run {
     RunKey = "monthly-brand-summary"
     Scope = scope
     Access = None
     Trigger = "report-schedule"
+    Moves = []
 }
```

A run a tolerance trigger enqueued is handed its moves by the job, each fact read as it stands when the job runs, and
the model is told what moved by fact id after its instruction. See
[grounded narratives: beyond a tolerance](../platform/grounded-narratives.md#the-triggers).
