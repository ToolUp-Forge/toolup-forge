# Concepts

How `ToolUp.Scheduling` works under the hood.

## Data model

Three primary entities:

### `Resource`

One bookable thing. Carries its own availability + slot configuration.

```fsharp
type BookableResource = {
    Id: ResourceId
    Type: string                      // entity-store discriminator
    Version: int
    ResourceType: string              // "Person" / "Room" / "Equipment" / caller-defined
    DisplayName: string
    Timezone: string                  // IANA tz name (e.g. "Europe/London")
    DefaultAvailability: AvailabilityWindow list
    Metadata: Map<string, string>
}

and AvailabilityWindow = {
    DayOfWeek: DayOfWeek option       // None = applies every day
    StartTime: TimeOnly               // local, inclusive
    EndTime: TimeOnly                 // local, exclusive; <= StartTime wraps midnight
    EffectiveFrom: DateOnly option
    EffectiveTo: DateOnly option
}
```

Persisted as a `IEntityStore` entity — hence the `Type` / `Version` fields. Multi-tenant deployments scope by team; a resource lives in one team's container.

One-off deviations from the weekly pattern are separate dated entities rather than a list on the resource, so a blocked afternoon and an opened Saturday are the same shape:

```fsharp
type AvailabilityException = {
    Id: string
    Type: string
    Version: int
    ResourceId: ResourceId
    Date: DateOnly
    Kind: ExceptionKind
    StartTime: TimeOnly option        // required for PartialBlock / ExtendedHours
    EndTime: TimeOnly option
    Reason: string option
}

and ExceptionKind =
    | FullDay        // unavailable all day; StartTime / EndTime ignored
    | PartialBlock   // unavailable during a window inside the day
    | ExtendedHours  // available OUTSIDE the default windows
```

### `TimeSlot`

A computed time interval against a resource. Slots aren't persisted — they're derived per query by `FindAvailableSlots` from `DefaultAvailability` + `AvailabilityException`s + existing `Booking`s. A slot carries no status: only free windows are emitted.

```fsharp
type TimeSlot = {
    Start: DateTimeOffset
    End: DateTimeOffset
    ResourceId: ResourceId
}
```

### `Booking`

A claim against a slot. Persisted.

```fsharp
type Booking = {
    Id: BookingId
    Type: string
    Version: int
    ResourceId: ResourceId
    Title: string
    StartUtc: DateTimeOffset
    EndUtc: DateTimeOffset
    Status: BookingStatus
    BookedBy: string                  // principal who created the booking
    BookedFor: string option          // when an admin books on someone's behalf
    Recurrence: RecurrenceRule option // Some = this is a series seed
    ParentBookingId: BookingId option // Some = an occurrence override of a series
    Metadata: Map<string, string>
}

and BookingStatus =
    | Tentative   // soft reservation; still counts for conflict detection
    | Confirmed   // hard reservation
    | Cancelled   // ignored by conflict detection
    | NoShow      // retained for audit, ignored by future conflict detection
```

There is no series identifier: a series is a seed booking carrying `Recurrence`, and an occurrence override points back at it through `ParentBookingId`.

## Slot derivation

`FindAvailableSlots` derives conflict-free windows rather than a graded slot grid. It walks the resource's default availability windows, subtracts existing bookings (ignoring `Cancelled` and `NoShow`), subtracts `FullDay` / `PartialBlock` exceptions, adds `ExtendedHours` exceptions, and emits slots of the requested duration on whatever boundaries survive:

```fsharp skip=signature
abstract FindAvailableSlots:
    scopeId: string * resourceId: ResourceId * window: DateRange * slotDurationMinutes: int -> Async<TimeSlot list>
```

Slot length is therefore a property of the *query*, not of the resource. Times are stored as `DateTimeOffset` in UTC and lifted against `BookableResource.Timezone` for the local-window comparison, so daylight saving is handled at evaluation time.

Result: no race condition between listing and booking, because slots are derived rather than persisted — and `Book` re-runs conflict detection before it writes regardless.

**A search is bounded before it starts.** The candidates are walked one slot length apart, so the work grows with the window divided by the slot length. `SlotSearchLimits.defaults` caps both: a window of at most **92 days** and at most **20 000 candidate slots** (a quarter of 15-minute slots fits; a month of one-minute slots does not). Through `ISchedulingApi.FindAvailableSlots` an over-limit search answers `Error (WindowTooWide …)` or `Error (TooManySlots …)` — a `SlotSearchRefusal` naming what was asked and the limit — before any slot is computed. A direct caller of `IBookingScheduler.FindAvailableSlots` on the shipped `BookingScheduler` gets an `ArgumentOutOfRangeException` naming the same refusal; check `SlotSearchLimits.check` first to branch instead.

## Concurrency model

Every booking write on the shipped `BookingScheduler` — `Book`, `Reschedule`, `Cancel`, `MarkNoShow` — runs under a lock per scope and `ResourceId`, a `SemaphoreSlim(1, 1)`. Conflict detection and the save it admits happen inside one hold of the lock, so two concurrent bookings for the same slot produce one booking and one `Conflicts` refusal, never two bookings. `Reschedule`, `Cancel` and `MarkNoShow` re-read the booking under the lock, so none of them acts on a copy another write has moved.

Per-resource lock means:
- Concurrent bookings against **different** resources don't contend (high throughput).
- Concurrent bookings against the **same** resource serialise (no double-booking).

The lock is in-process: it serialises the writes one server instance makes. A deployment that runs several instances against one store serialises per resource across them with an `IBookingScheduler` of its own — a single grain or actor per resource, or a distributed lock around the same detect-then-save step (portability rule 5 on the interface). See [extending.md](extending.md).

The `SemaphoreSlim` instances live for the process lifetime, one per resource ever written; a deployment cycling thousands of resources a day keeps that many small objects (each is about 80 bytes).

## Who may change what

`ISchedulingApi` runs inside the caller's own storage scope, and inside it the handler gates the writes that change something another member owns, through the platform's shared write gate (`WriteGate.require`):

| Call | Who may make it |
|---|---|
| `Book` | anyone in the scope. The server sets the new booking's `Id`, `BookedBy` (the caller) and `Version`; whatever the client sent there is discarded, so `Book` only ever creates. |
| `Cancel`, `Reschedule`, `MarkNoShow` | the user who booked it, or an Owner/Admin of the team. |
| `RegisterResource`, `AddAvailabilityException`, `RemoveAvailabilityException` | an Owner/Admin of the team. |
| every read, `DetectConflicts`, `ExpandRecurrence`, `FindAvailableSlots` | anyone in the scope. |

A signed-in user in its personal scope owns the scope and passes the gate; a service account passes where it declares `Write` on the module name `_scheduling` (`SchedulingApiHandler.WriteSurface`); a share-link claim bearer and a publication reader are refused. A refused gated write answers `Error (NotPermitted reason)`, a `SchedulingError`, beside `Error (BookingFailed e)` for the scheduler's own refusals.

## Recurrence expansion

`RecurrenceRule` is RFC 5545-inspired but simplified — sufficient for common booking patterns.

```fsharp
type RecurrenceRule = {
    Frequency: RecurrenceFrequency
    Interval: int
    ByWeekday: DayOfWeek list
    Until: DateTimeOffset option
    Count: int option
}
```

There is no `ByDayOfMonth`: monthly recurrence repeats on the start date's day-of-month, and the
day-of-month *set* RFC 5545 allows is one of the parts this simplification drops.

`RecurrenceExpander.expand` is pure:

```fsharp skip=fragment
let expand (rule: RecurrenceRule) (startDate: DateTime) : DateTime list =
    // ...
```

Termination:
- `Count = Some N` — exactly N occurrences.
- `Until = Some date` — occurrences up to and including the date.
- Both — whichever ends sooner.
- Neither — error at validation; rules must terminate.

### What's NOT supported

- Multiple `BYDAY` modifiers like RFC 5545's `1MO` (first Monday of month). The `ByDayOfWeek` field is unmodified — every match.
- Exception dates (`EXDATE`). Use one-off `Cancel` after series-book.
- Complex business-day rules (work-week-only, exclude bank holidays). Either:
  - Use `BlockedTime`s to overlay holidays per resource.
  - Or filter the expanded dates client-side before book-series.

For richer recurrence, an `IRecurrenceProvider` extension point (deferred) would slot in a full RFC 5545 expander.

## iCalendar export

```fsharp skip=fragment
let! ics = schedulingApi.ExportICalendar resourceId
// ics : string (RFC 5545-compliant .ics content)
```

Output format:

```
BEGIN:VCALENDAR
VERSION:2.0
PRODID:-//ToolUp//Scheduling//EN
BEGIN:VEVENT
UID:booking-{bookingId}@toolup
DTSTAMP:20260512T140000Z
DTSTART:20260512T140000Z
DTEND:20260512T150000Z
SUMMARY:{booking notes or resource name}
END:VEVENT
END:VCALENDAR
```

Consumers (Google Calendar, Outlook, Apple Calendar) subscribe via `webcal://...` URLs. The endpoint can be served from a public URL with token-gated access — per-customer "your calendar" subscriptions are a common pattern.

Cancelled bookings are excluded from the export. Series bookings are exported as individual events (not as `RRULE`); the calendar shows N separate events, which is what most consumers want.

## Audit + observability

Three audit events under `_platform.audit`:
- `BookingCreated` — new booking confirmed.
- `BookingCancelled` — booking cancelled (caller must own the booking or be team admin).
- `ResourceUpdated` — resource definition changed (admin-only).

Each event carries actor, resource id, booking id, server-side timestamp. Replicated by audit-sink subsystem for compliance trails.

`SchedulingHealth` `IHealthCheck` probe verifies the scheduler can read from `IEntityStore`; self-registered via DI.

## Scope isolation

Resources are persisted in `team-{teamId}` containers (in `Team` / `MultiTeam` modes) or `user-{userId}` (in `Individual` mode). Bookings inherit the resource's scope. Team A's resources and bookings are never visible to Team B's callers.

In `Anonymous` / `AuthenticatedEphemeral` modes, scheduling works but data doesn't persist beyond the session — useful for dev / demo but not production.

## Performance

- **`ListSlots` cost**: O(slots_in_range × bookings_in_range). Bookings indexed on `(ResourceId, Start)` so the range query is fast. Single-resource one-week queries return in <50ms even with thousands of bookings.
- **`Book` cost**: one entity-store read (for conflict check) + one write, under the resource's lock — typically <10ms per booking.
- A recurring series is booked one occurrence at a time; there is no series call, so no lock spans the series.

For high-frequency booking (real-time bidding, ticketing platforms), the per-resource lock would bottleneck — distributed-lock companions are the migration path.

## What scheduling does NOT cover

- **Notifications** — sending email confirmations, SMS reminders. Use `INotificationSink` — wire a workflow action via `ToolUp.Forms` if you want the form-driven shape, or call the sink directly from your module.
- **Payment** — collecting deposits, processing refunds on cancel. Out of scope; integrate Stripe / payment provider at the module layer.
- **Customer notes** — bookings have `Notes: string option`, not a full CRM record. For customer history, use a custom entity store via `IEntityStore` directly.
- **Group bookings** — N customers in one slot. Express via N parallel `Resource`s of the same kind ("Class A1", "Class A2", ...).
- **Wait lists** — when a booked customer cancels, auto-promote from a wait list. Out of scope; build as a custom module emitting a `Cancellation` event that subscribers handle.

**Two-way calendar sync is covered** (since Phase 20a): an `ICalendarBridge` per provider plus the `CalendarSync` engine mirror bookings into an external calendar and pull edits made there back, so external events block slots as ordinary bookings. See [Two-way calendar sync](extending.md#two-way-calendar-sync) for the seam, the shipped CalDAV and Google Calendar providers, and how to write another.

For any of these, the right shape is a custom module on top of `IBookingScheduler`. The scheduler covers the low-level concurrency-safe booking primitive; richer flows compose on top.

## Six-rule portability audit

`IBookingScheduler` satisfies the six portability rules:
- Identity by value — `ResourceId` / `BookingId` are strings.
- Async at every boundary.
- No callback / supervision hooks.
- Stateless between invocations.
- Per-resource ordering (rule 5 — single-resource ordering preserved).
- Precision floor: minute. Sub-minute booking is rejected at validation.

Conformance: `IBookingSchedulerContract` test pack covers the booking + concurrency + conflict semantics. Drop-in alternatives validate against the same pack.
