# forge#1260: a grounded run publishes under an address, and a declared page reads it by a route capture

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server (`GroundedNarrativeDefinition.Address`, `GroundedNarrativeDefinition.withAddress`,
`GroundedNarrativeTags`) and ToolUp.PublicRendering (`ServedNarrative.Capture`, `DeclaredPage.Id`,
`DeclaredPages.idOf`, `DeclaredNarrativeRead`). Composition profile `server-app-host` 7.13.

**Breaking for literals:** `ServedNarrative` gains `Capture` and `DeclaredPage` gains `Id`, so a record literal of
either adds the field; `GroundedNarrativeDefinition` gains `Address`, which `GroundedNarrativeDefinition.create` sets.
A `DeclaredNarrativeRead` written by hand takes the address as its second argument. `DeclaredPages.narrativeReadIn` and
`DeclaredPages.noNarrative` are unchanged in use.

**Affected:** an application that declares pages, and one that reads the narrative store from a page's own body to
serve a dated report, blocking on the read and inferring the day from what the report cites.

## The change

Give each declared page its id, and each served narrative its capture (`None` keeps the latest narrative):

```diff
 {
+    Id = "insights"
     Route = "insights/latest"
     ...
     Narrative = Some {
         Run = "daily"
+        Capture = None
         Body = fun _ document -> Narrative document
         PublishingPrincipal = Some "svc-publisher"
     }
 }
```

To serve a report per day, give the run an address and the page a capture, and delete the page body's own store read:

```diff
 let daily =
     GroundedNarrativeDefinition.create "daily" ...
+    |> GroundedNarrativeDefinition.withAddress (fun context -> async { return Ok (dayOf context) })

 {
     Id = "reports"
     Route = "reports/{date}"
     Captures = [ "date", DeclaredPages.Capture.date ]
-    Body = fun captures -> readStoreAndRender captures["date"]
+    Body = fun _ -> Html ""
-    Narrative = None
+    Narrative = Some { Run = "daily"; Capture = Some "date"; Body = render; PublishingPrincipal = ... }
 }
```

The address is computed when the run starts, so a run overtaken by the next delivery keeps its own day. A layout that
matched routes to find which page it frames reads `DeclaredPages.idOf page` instead.

Every run now also carries `GroundedNarrativeTags.run key`, the tag a declared page selects the latest narrative by; a
deployment that added `grounded-run:<key>` with `withTags` to make a declared page find its run can drop it.

## What it refuses

At compose: a blank or repeated page id, and a `Capture` the page's route does not have. At run time: an address the
function cannot compute, or a blank one, fails the run before the model is called, and nothing is published.

## Verify and roll back

`dotnet build`, then request a dated page for a day the run published and one it did not: the first serves that day's
narrative, the second answers 404 to an admitted reader. To roll back, restore the page body's read and remove the
address; narratives already published keep their tags and nothing else changes shape.
