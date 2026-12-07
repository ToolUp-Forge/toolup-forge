module ToolUp.Scheduling.SchedulingApi

open System
open ToolUp.Platform // forge-native auth attributes
open ToolUp.Scheduling.SchedulingTypes

// ─── ToolUp.Remoting wire contract ───────────────────────────────────
//
// The client-facing API. Method shapes mirror `IBookingScheduler` minus
// the per-request `scopeId` / actor parameters — those are resolved
// server-side from the caller's `AccessContext`, and so are a new
// booking's `Id` and `BookedBy`.
//
// Read methods return data directly; write methods return a `Result` so
// the UI can branch on conflict / not-found / invalid-shape /
// storage-failure cases (`BookingError`). The writes the handler gates —
// changing a booking, and every resource-definition write — answer
// `SchedulingError`, which adds the gate's refusal beside the scheduler's
// own error. A slot search outside `SlotSearchLimits` answers a
// `SlotSearchRefusal` before any slot is computed.

/// Reschedule request payload — a tagged record so ToolUp.Remoting
/// serialises the three positional arguments as a single named tuple
/// on the wire.
type RescheduleRequest = {
    Id: BookingId
    NewStart: DateTimeOffset
    NewEnd: DateTimeOffset
}

/// `ListAvailableSlots` request payload — `Window` is the candidate
/// window, `SlotDurationMinutes` is the requested slot length.
type SlotSearchRequest = {
    // ResourceId is a string alias; a blank id can only miss the
    // resource lookup, so the dispatcher rejects it up-front.
    [<NotEmpty>]
    ResourceId: ResourceId
    Window: DateRange
    // A zero / negative slot length is malformed — no schedule can
    // satisfy it. Rejected before the slot search runs.
    [<MinValue 1.0>]
    SlotDurationMinutes: int
}

/// What a gated scheduling write answers when it does not succeed.
type SchedulingError =
    /// The scheduler ran the write and refused it: a conflict, an unknown
    /// id, a malformed window, a storage failure.
    | BookingFailed of BookingError
    /// The caller may not make this write. A booking is changed only by the
    /// user who booked it or by an Owner/Admin of the scope; a resource and
    /// its availability exceptions only by an Owner/Admin. `reason` is the
    /// write gate's refusal in words.
    | NotPermitted of reason: string

/// The bounds a slot search runs within. A search is refused, before any
/// slot is computed, when its window spans more than `MaxWindowDays` or
/// holds more than `MaxSlots` candidate slots of the requested length.
type SlotSearchLimits = { MaxWindowDays: int; MaxSlots: int }

/// Why a slot search was refused.
type SlotSearchRefusal =
    /// The window spans `requestedDays`, more than the `maxDays` a search
    /// may cover. Narrow the window.
    | WindowTooWide of requestedDays: float * maxDays: int
    /// The window holds `requestedSlots` candidate slots of the requested
    /// length, more than the `maxSlots` a search may examine. Narrow the
    /// window or lengthen the slot.
    | TooManySlots of requestedSlots: int64 * maxSlots: int

[<RequireQualifiedAccess>]
module SlotSearchLimits =

    /// A quarter of a year, and 20 000 candidate slots: a 92-day window of
    /// 15-minute slots fits; a week of one-minute slots fits; a window of
    /// years, or a month of one-minute slots, is refused.
    let defaults = {
        MaxWindowDays = 92
        MaxSlots = 20_000
    }

    /// The verdict for a search over `window` in slots of
    /// `slotDurationMinutes`. An empty or inverted window holds no slot and
    /// passes (the search then finds none).
    let check
        (limits: SlotSearchLimits)
        (window: DateRange)
        (slotDurationMinutes: int)
        : Result<unit, SlotSearchRefusal> =
        let span = window.End - window.Start

        if span.TotalDays > float limits.MaxWindowDays then
            Error(WindowTooWide(span.TotalDays, limits.MaxWindowDays))
        else
            let candidates =
                if span <= TimeSpan.Zero then
                    0L
                else
                    int64 (span.TotalMinutes / float (max 1 slotDurationMinutes))

            if candidates > int64 limits.MaxSlots then
                Error(TooManySlots(candidates, limits.MaxSlots))
            else
                Ok()

/// ToolUp.Remoting record-of-functions. Each call goes over HTTP via
/// `ToolUp.Remoting.Client` proxy; server-side handler in
/// `Server/SchedulingApiHandler.fs` resolves the AccessContext,
/// applies write gating, and delegates to `IBookingScheduler`.
type ISchedulingApi = {
    // Every method is `AllowAnonymous` at the dispatcher: a caller with a
    // resolved session scope (an anonymous-mode session included) reaches
    // the handler, and `StorageScope` isolation keeps it in its own scope.
    // Inside the scope the handler gates the writes that change what
    // someone else owns, through the platform's shared write gate.

    // ─── Resources (Owner/Admin) ─────────────────────────────────
    [<AllowAnonymous>]
    RegisterResource: BookableResource -> Async<Result<unit, SchedulingError>>
    [<AllowAnonymous>]
    GetResource: ResourceId -> Async<BookableResource option>
    [<AllowAnonymous>]
    ListResources: unit -> Async<BookableResource list>

    // ─── Bookings ────────────────────────────────────────────────
    /// Creates a booking. The server sets `Id`, `BookedBy` (the caller)
    /// and `Version`, whatever the client sent; an existing booking is
    /// never overwritten through `Book`.
    [<AllowAnonymous>]
    Book: Booking -> Async<Result<Booking, BookingError>>
    [<AllowAnonymous>]
    GetBooking: BookingId -> Async<Booking option>
    /// The booking's owner, or an Owner/Admin.
    [<AllowAnonymous>]
    Cancel: BookingId * string -> Async<Result<unit, SchedulingError>>
    /// The booking's owner, or an Owner/Admin.
    [<AllowAnonymous>]
    Reschedule: RescheduleRequest -> Async<Result<Booking, SchedulingError>>
    /// The booking's owner, or an Owner/Admin.
    [<AllowAnonymous>]
    MarkNoShow: BookingId -> Async<Result<unit, SchedulingError>>
    [<AllowAnonymous>]
    ListBookings: ResourceId * DateRange -> Async<Booking list>

    // ─── Availability (Owner/Admin) ──────────────────────────────
    [<AllowAnonymous>]
    AddAvailabilityException: AvailabilityException -> Async<Result<unit, SchedulingError>>
    [<AllowAnonymous>]
    RemoveAvailabilityException: string -> Async<Result<unit, SchedulingError>>
    [<AllowAnonymous>]
    ListAvailabilityExceptions: ResourceId * DateRange -> Async<AvailabilityException list>

    // ─── Read-only utilities ─────────────────────────────────────
    /// Bounded by `SlotSearchLimits.defaults`.
    [<AllowAnonymous>]
    FindAvailableSlots: SlotSearchRequest -> Async<Result<TimeSlot list, SlotSearchRefusal>>
    [<AllowAnonymous>]
    DetectConflicts: Booking -> Async<BookingConflict list>
    [<AllowAnonymous>]
    ExpandRecurrence: Booking * DateRange -> Async<Booking list>
}

/// HTTP route prefix for the scheduling API. Mirrors
/// `IPlatformApi.routeBuilder` convention so the client proxy and
/// the server handler agree on URL shape without naming the routes
/// individually.
let routeBuilder (typeName: string) (methodName: string) : string =
    sprintf "/api/%s/%s" typeName methodName