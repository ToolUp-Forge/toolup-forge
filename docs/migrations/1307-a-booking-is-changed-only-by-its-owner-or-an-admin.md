# Phase 1307: a booking is changed only by its owner or an admin

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Who this is for:** a client of `ISchedulingApi`, and a direct caller of `IBookingScheduler.FindAvailableSlots`.
**Breaking:** the gated writes and the slot search answer new error types.

## What changes

1. **`Book` only creates.** The server sets the new booking's `Id`, `BookedBy` (the caller) and `Version`,
   whatever the client sent. Before this change a client could overwrite another member's booking by reusing
   its `Id`, and record any user as its booker. Changing a booking is `Reschedule`, `Cancel` or `MarkNoShow`.
   `Book` still answers `Result<Booking, BookingError>`.
2. **Changing a booking needs its owner or an Owner/Admin.** `Cancel`, `Reschedule` and `MarkNoShow` pass for
   the user who booked it; anyone else passes the shared write gate (`WriteGate.require`): an Owner or Admin
   of the team, a signed-in user in its personal scope, a service account that declares `Write` on
   `_scheduling` (`SchedulingApiHandler.WriteSurface`). A share-link claim bearer and a publication reader are
   refused.
3. **Defining a resource needs an Owner/Admin.** `RegisterResource`, `AddAvailabilityException` and
   `RemoveAvailabilityException` pass the same gate.
4. **The six gated calls answer `SchedulingError`:** `NotPermitted reason` when the gate refuses,
   `BookingFailed error` carrying the `BookingError` the scheduler answered before.
5. **Booking writes serialise per resource.** `BookingScheduler` runs conflict detection and the save under
   one in-process lock per resource, so two concurrent bookings for one slot produce one booking and one
   `Conflicts`. Nothing to change; a multi-instance deployment still brings its own `IBookingScheduler`.
6. **The slot search is bounded.** `ISchedulingApi.FindAvailableSlots` answers
   `Result<TimeSlot list, SlotSearchRefusal>`: `WindowTooWide` past 92 days, `TooManySlots` past 20 000
   candidate slots (`SlotSearchLimits.defaults`), refused before anything is computed.
   `BookingScheduler.FindAvailableSlots` raises `ArgumentOutOfRangeException` for the same request.

## Do this

```fsharp skip=fragment
// A gated write: the scheduler's error moved one case down.
match! schedulingApi.Cancel(bookingId, reason) with
| Ok() -> ()
| Error(NotPermitted why) -> showRefusal why
| Error(BookingFailed(UnknownBooking id)) -> showMissing id
| Error(BookingFailed other) -> showError other

// The slot search: unwrap the result, and narrow the window on a refusal.
match! schedulingApi.FindAvailableSlots request with
| Ok slots -> render slots
| Error(WindowTooWide _ | TooManySlots _) -> askForNarrowerWindow ()
```

Stop sending a meaningful `Id`, `BookedBy` or `Version` to `Book`; read them from the booking it returns. A
server-side caller of `IBookingScheduler.FindAvailableSlots` checks `SlotSearchLimits.check
SlotSearchLimits.defaults window slotMinutes` first. A service account that changed other members' bookings
or defined resources declares `Write` on `_scheduling`.
