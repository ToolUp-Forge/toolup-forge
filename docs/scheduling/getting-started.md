# Getting started with ToolUp.Scheduling

End-to-end walkthrough: define a bookable resource, book a slot, render a calendar.

## Prerequisites

- A working ToolUp Platform app.
- `IEntityStore` enabled — `ServerConfig.Stores.EntityStore = FeatureMode.Enabled`. Resources and bookings persist as entities.

## 1. Add the packages

```xml
<ItemGroup>
  <PackageReference Include="ToolUp.Scheduling.Server" />
</ItemGroup>
```

## 2. Define a resource

A `BookableResource` represents one bookable thing — a chair, a room, a person's calendar, a piece of equipment. The resource carries the timezone once; window times are local to it.

```fsharp
open ToolUp.Scheduling

let window (day: DayOfWeek) (fromH: int) (toH: int) : AvailabilityWindow = {
    DayOfWeek = Some day
    StartTime = TimeOnly(fromH, 0)
    EndTime = TimeOnly(toH, 0)
    EffectiveFrom = None
    EffectiveTo = None
}

let stylistOne: BookableResource = {
    Id = "stylist-1"
    Type = "BookableResource"
    Version = 0
    ResourceType = "Person"
    DisplayName = "Jane (Senior Stylist)"
    Timezone = "Europe/London"
    DefaultAvailability = [
        // Mon-Fri 09:00-17:00 local
        window DayOfWeek.Monday 9 17
        window DayOfWeek.Tuesday 9 17
        window DayOfWeek.Wednesday 9 17
        window DayOfWeek.Thursday 9 17
        window DayOfWeek.Friday 9 17
        // Saturday 10:00-14:00
        window DayOfWeek.Saturday 10 14
    ]
    Metadata = Map [ "speciality", "Cuts, colours, consultations" ]
}
```

`AvailabilityWindow`s repeat weekly (`DayOfWeek = None` means every day). One-off blackouts and one-off extra hours are separate `AvailabilityException` records against a specific date, not a list on the resource. Slot length is chosen per query rather than baked into the resource.

## 3. Wire the scheduling companion

```fsharp
ServerApp.empty
|> ServerApp.withConfig {
    ServerConfig.defaults with
        Stores = {
            ServerConfig.defaults.Stores with
                EntityStore = FeatureMode.Enabled
        }
}
|> ServerApp.withAuth authProvider
|> ServerApp.addModules modules
|> withScheduling (SchedulingOptions.create ())
|> ServerApp.run
```

That's it. The scheduling API + persistence is now in place. Register `stylistOne` at runtime with `ISchedulingApi.RegisterResource` — resources are per-scope data, not compose-time configuration.

## 4. Find free slots in a date range

Client-side. There is no shipped `ToolUp.Scheduling.Client` package and no shipped proxy value — the consumer builds its own `ISchedulingApi` proxy over `SchedulingApi.routeBuilder` (see [api-reference.md](api-reference.md#client-tier)) and calls through it:

```fsharp
let weekOfSlots = async {
    let oneWeek: DateRange = {
        Start = DateTimeOffset(2026, 5, 12, 0, 0, 0, TimeSpan.Zero)
        End = DateTimeOffset(2026, 5, 19, 0, 0, 0, TimeSpan.Zero)
    }

    let! search =
        schedulingApi.FindAvailableSlots {
            ResourceId = "stylist-1"
            Window = oneWeek
            SlotDurationMinutes = 60
        }

    match search with
    // slots : TimeSlot list — only FREE windows are emitted
    | Ok slots -> return slots
    // The search is bounded: at most 92 days, at most 20 000 candidate
    // slots (`SlotSearchLimits.defaults`). Narrow the window to fit.
    | Error(WindowTooWide(requestedDays, maxDays)) ->
        printfn $"A {requestedDays:F0}-day window is wider than the {maxDays} days a search covers"
        return []
    | Error(TooManySlots(requested, maxSlots)) ->
        printfn $"{requested} candidate slots is more than the {maxSlots} a search examines"
        return []
}
```

Slot length is a property of the query (`SlotDurationMinutes`), not of the resource. `TimeSlot`:

```fsharp
type TimeSlot = {
    Start: DateTimeOffset
    End: DateTimeOffset
    ResourceId: ResourceId
}
```

The server derives slots from the resource's `DefaultAvailability` windows, subtracts existing bookings (ignoring `Cancelled` and `NoShow`), subtracts `FullDay` / `PartialBlock` exceptions, adds `ExtendedHours` exceptions, and emits a slot on every surviving boundary. **A slot carries no status** — an occupied or blocked window simply is not emitted, so there is nothing to branch on.

## 5. Book a slot

```fsharp
let bookColourAndCut = async {
    let! result =
        schedulingApi.Book {
            // The server sets `Id`, `BookedBy` and `Version` on a new
            // booking; these values are placeholders it discards.
            Id = ""
            // The entity-store discriminator — the constant the three
            // scheduling registrations use, never a domain label.
            Type = "Booking"
            Version = 0
            ResourceId = "stylist-1"
            Title = "Jane Smith — colour + cut"
            StartUtc = DateTimeOffset(2026, 5, 12, 14, 0, 0, TimeSpan.Zero)
            EndUtc = DateTimeOffset(2026, 5, 12, 15, 0, 0, TimeSpan.Zero)
            Status = Confirmed
            BookedBy = currentUserId
            BookedFor = None
            Recurrence = None
            ParentBookingId = None
            Metadata = Map.empty
        }

    match result with
    | Ok booking -> printfn $"Booked — reference {booking.Id}"

    // Every schedule disagreement arrives as ONE `Conflicts` case
    // carrying the full list, so the UI can surface every reason at
    // once rather than only the first.
    | Error(Conflicts conflicts) ->
        for conflict in conflicts do
            match conflict with
            | OverlappingBooking existing -> printfn $"Overlaps booking {existing}"
            | OutsideAvailability _ -> printfn "Outside the stylist's availability windows"
            | ResourceUnavailable exc -> printfn $"Blocked by an availability exception on {exc.Date}"
            | RecurrenceOverflow(_, emitted) -> printfn $"Recurrence expanded past the cap after {emitted}"

    | Error(UnknownResource id) -> printfn $"No resource {id} in this scope"
    | Error(UnknownBooking id) -> printfn $"No booking {id} in this scope"
    | Error(InvalidRecurrence message)
    | Error(InvalidWindow message)
    | Error(StorageFailure message) -> printfn $"Booking failed: {message}"
}
```

`BookingError` has no `SlotOccupied` or `ResourceNotFound` case — the first is a `BookingConflict` (`OverlappingBooking`) delivered inside `Conflicts`, the second is `UnknownResource`. `Book` only ever creates: the server sets the new booking's `Id`, `BookedBy` (the caller) and `Version`, so a booking cannot be overwritten or attributed to someone else through it. Changing a booking is `Reschedule`, `Cancel` or `MarkNoShow`.

**Two concurrent bookings for one slot produce one booking and one conflict.** The shipped `BookingScheduler` runs conflict detection and the save under a lock per resource. The lock is in-process; a deployment running several instances against one store replaces `IBookingScheduler` with one that serialises per resource across them — see [concepts.md](concepts.md#concurrency-model).

## 6. Cancel a booking

```fsharp
let cancel = async {
    let! result = schedulingApi.Cancel(bookingId, "Customer rang to cancel")

    match result with
    | Ok() -> printfn "Cancelled"
    // Only the user who booked it, or a team Owner/Admin, changes a booking.
    | Error(NotPermitted reason) -> printfn $"Not yours to cancel: {reason}"
    | Error(BookingFailed error) -> printfn $"Cancel failed: %A{error}"
}
```

`Cancel` takes the reason alongside the id, and is idempotent — cancelling twice succeeds and emits `BookingCancelled` only on the first transition. A cancelled booking is ignored by conflict detection, so its window frees up for re-booking. `Cancel`, `Reschedule` and `MarkNoShow` are open to the user who booked it and to an Owner/Admin of the team; anyone else gets `Error (NotPermitted reason)`. Defining resources and their availability exceptions is for an Owner/Admin — see [concepts.md](concepts.md#who-may-change-what).

## 7. Render a calendar grid (UI)

The SDK ships no built-in calendar UI — the data primitives let you render whatever grid your module needs:

```fsharp
open Feliz

// slots : TimeSlot list — FindAvailableSlots emits only free windows, so
// there is no per-slot status to branch on.
let calendarView (slots: TimeSlot list) =
    Html.div [
        prop.className "calendar-grid"
        prop.children [
            for slot in slots do
                Html.div [
                    prop.className "slot-free"
                    prop.text (slot.Start.ToString("HH:mm"))
                    prop.onClick (fun _ -> bookSlot slot)
                ]
        ]
    ]
```

For complex calendar shapes (week view, month view, drag-to-extend slot), use a Feliz wrapper around a calendar component library (FullCalendar, React Big Calendar). The SDK doesn't bundle one; consumers pick what fits.

## 8. Recurring bookings

For recurring appointments ("weekly therapy session for 12 weeks"):

```fsharp
let weeklyRule: RecurrenceRule = {
    Frequency = Weekly
    Interval = 1
    ByWeekday = [ DayOfWeek.Tuesday ]
    Count = Some 12
    Until = None
}

// `expand` is pure, and it takes a SEED BOOKING rather than a start
// date: each occurrence is the seed with `StartUtc` / `EndUtc` shifted,
// so the duration and every other field carry over unchanged.
let seed = {
    baseBooking with
        StartUtc = DateTimeOffset(2026, 5, 12, 14, 0, 0, TimeSpan.Zero)
        EndUtc = DateTimeOffset(2026, 5, 12, 15, 0, 0, TimeSpan.Zero)
        Recurrence = Some weeklyRule
}

let searchWindow: DateRange = {
    Start = DateTimeOffset(2026, 5, 12, 0, 0, 0, TimeSpan.Zero)
    End = DateTimeOffset(2026, 8, 12, 0, 0, 0, TimeSpan.Zero)
}

let occurrences = RecurrenceExpander.expand seed weeklyRule searchWindow

// Book each occurrence. `expand` clones the seed, so every occurrence
// carries the seed's id; the server gives each booking its own.
let bookEach = async {
    for occurrence in occurrences do
        let! _ = schedulingApi.Book occurrence
        ()
}
```

The window is the third bound, alongside the rule's own `Count` and `Until`; expansion also stops at a hard cap of 10,000 occurrences. If any individual booking fails (conflict, outside availability), the loop continues; the caller decides whether to roll back the already-booked dates or partially proceed.

There is **no `BookSeries` call** — `ISchedulingApi` books one occurrence at a time. "All twelve weeks or none" is a caller-side two-phase over `DetectConflicts`:

```fsharp
let bookSeries (occurrences: Booking list) = async {
    let! probes =
        occurrences
        |> List.map (fun occurrence -> async {
            let! conflicts = schedulingApi.DetectConflicts occurrence
            return occurrence, conflicts
        })
        |> Async.Sequential

    let clashes =
        probes
        |> Array.filter (fun (_, conflicts) -> not (List.isEmpty conflicts))
        |> Array.map (fun (occurrence, _) -> occurrence.StartUtc)
        |> List.ofArray

    if not (List.isEmpty clashes) then
        // Nothing was booked — `clashes` are the dates that would fail.
        return Error clashes
    else
        let booked = ResizeArray<Booking>()

        for occurrence in occurrences do
            match! schedulingApi.Book occurrence with
            | Ok b -> booked.Add b
            | Error _ -> () // lost a race since the probe

        return Ok(List.ofSeq booked)
}
```

This is check-then-act across the series, not a transaction: `DetectConflicts` is a pure read, so a concurrent caller can claim a window between the probe and the booking. Each `Book` is still safe on its own — it re-runs detection under the resource's lock, so a lost race is a `Conflicts` refusal, never a double booking — but the series as a whole can end partly booked, and the caller decides what to do with the dates it lost.

## 9. Export to iCalendar

There is no `ExportICalendar` call on the API — the `iCalendar` module is a pure codec, and serving `.ics` is your module's route to write:

```fsharp
let ics (bookings: Booking list) =
    iCalendar.emit {
        Version = "2.0"
        ProdId = iCalendar.CanonicalProdId
        Events = bookings |> List.map iCalendar.bookingToVEvent
    }
```

Serve it as a download:

```fsharp
let icalRoute: HttpHandler =
    fun next ctx -> task {
        let resourceId = ctx.Request.Query["resource"].ToString()
        let scheduler = ctx.RequestServices.GetRequiredService<IBookingScheduler>()
        // Every IBookingScheduler method is scope-first and tupled.
        let! bookings = scheduler.ListBookings(scopeId, resourceId, exportWindow) |> Async.StartAsTask
        ctx.SetContentType "text/calendar"
        ctx.SetHttpHeader("Content-Disposition", "attachment; filename=bookings.ics")
        return! ctx.WriteStringAsync(ics bookings)
    }
```

`bookingToVEvent` is lossy — `Status`, `BookedBy`, `BookedFor`, `ParentBookingId` and `Metadata` have no iCal representation. That is the right trade for a calendar client that does not speak ToolUp; use `vEventToBooking` with a `defaults` booking to restore them on import.

## Next steps

- [concepts.md](concepts.md) — data model, concurrency model, recurrence semantics, iCalendar wire format.
- [api-reference.md](api-reference.md) — full public surface.
- [extending.md](extending.md) — custom `IBookingScheduler` impls, multi-resource patterns, calendar UI.
