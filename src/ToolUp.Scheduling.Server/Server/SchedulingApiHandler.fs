module ToolUp.Scheduling.SchedulingApiHandler

open System
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.EntityTypes
open ToolUp.Scheduling.SchedulingTypes
open ToolUp.Scheduling.SchedulingApi
open ToolUp.Scheduling.IBookingScheduler

// ─── ToolUp.Remoting handler ─────────────────────────────────────
//
// Builds a per-request `ISchedulingApi` from the request's
// `AccessContext` and an `IBookingScheduler` pulled from DI.
// `ScopeResolutionMiddleware` stamps the principal on
// `HttpContext.Items` ahead of the handler, so resolution is
// synchronous; we read it and delegate.
//
// **What the handler gates, inside the caller's scope:**
//   - `Book` creates: the server sets the new booking's `Id`, `BookedBy`
//     (the caller) and `Version`, whatever the client sent, so `Book`
//     can never overwrite an existing booking or name another booker.
//   - `Cancel` / `Reschedule` / `MarkNoShow`: the user who booked it
//     changes its own booking; anyone else passes `WriteGate.require` on
//     `WriteSurface` (Owner/Admin in a team, a service account that
//     declares `Write` there).
//   - `RegisterResource` / `AddAvailabilityException` /
//     `RemoveAvailabilityException` define the resource: they pass
//     `WriteGate.require` on `WriteSurface`.
//   - `FindAvailableSlots` runs only within `SlotSearchLimits.defaults`.
//   - Reads are open to every caller in the scope.

/// The module name a service account declares `Write` on to change other
/// people's bookings and to define resources through this API
/// (`WriteGate.require`).
[<Literal>]
let WriteSurface = "_scheduling"

let schedulingApi (scheduler: IBookingScheduler) (ctx: HttpContext) : ISchedulingApi =
    let access =
        AccessContext.ofItems ctx.Items
        |> Option.defaultWith (fun () -> AccessContext.unresolved "SchedulingApiHandler")

    let userId = AccessContext.callerId access

    let scopeId =
        match access.StorageScope with
        | Some scope -> scope.ScopeId
        | None -> userId

    // The caller, as the resource / availability writes record it; the
    // booking operations pass the same user as `actorUserId`.
    let principal = EntityPrincipal.ofPrincipal userId

    /// `write` when the write gate admits the caller to `act`.
    let gated (act: string) (write: unit -> Async<Result<'T, BookingError>>) : Async<Result<'T, SchedulingError>> = async {
        match! WriteGate.require (WriteGate.teamsOf ctx) WriteSurface access with
        | Error refusal -> return Error(NotPermitted(WriteGate.describe act refusal))
        | Ok() ->
            let! result = write ()
            return result |> Result.mapError BookingFailed
    }

    /// `write` when the caller booked booking `id`, or the write gate
    /// admits it to change another member's booking.
    let ownerOrGated (id: BookingId) (write: unit -> Async<Result<'T, BookingError>>) = async {
        match! scheduler.GetBooking(scopeId, id) with
        | None -> return Error(BookingFailed(UnknownBooking id))
        | Some booking when booking.BookedBy = userId ->
            let! result = write ()
            return result |> Result.mapError BookingFailed
        | Some _ -> return! gated "change another member's booking" write
    }

    {
        RegisterResource =
            fun resource ->
                gated "define bookable resources" (fun () -> scheduler.RegisterResource(scopeId, principal, resource))
        GetResource = fun id -> scheduler.GetResource(scopeId, id)
        ListResources = fun () -> scheduler.ListResources scopeId

        Book =
            fun booking ->
                let created = {
                    booking with
                        Id = Guid.NewGuid().ToString("N")
                        Version = 0
                        BookedBy = userId
                }

                scheduler.Book(scopeId, created, userId)
        GetBooking = fun id -> scheduler.GetBooking(scopeId, id)
        Cancel = fun (id, reason) -> ownerOrGated id (fun () -> scheduler.Cancel(scopeId, id, reason, userId))
        Reschedule =
            fun req ->
                ownerOrGated req.Id (fun () -> scheduler.Reschedule(scopeId, req.Id, req.NewStart, req.NewEnd, userId))
        MarkNoShow = fun id -> ownerOrGated id (fun () -> scheduler.MarkNoShow(scopeId, id, userId))
        ListBookings = fun (resourceId, window) -> scheduler.ListBookings(scopeId, resourceId, window)

        AddAvailabilityException =
            fun exc ->
                gated "define resource availability" (fun () ->
                    scheduler.AddAvailabilityException(scopeId, principal, exc))
        RemoveAvailabilityException =
            fun id ->
                gated "define resource availability" (fun () ->
                    scheduler.RemoveAvailabilityException(scopeId, principal, id))
        ListAvailabilityExceptions =
            fun (resourceId, window) -> scheduler.ListAvailabilityExceptions(scopeId, resourceId, window)

        FindAvailableSlots =
            fun req -> async {
                match SlotSearchLimits.check SlotSearchLimits.defaults req.Window req.SlotDurationMinutes with
                | Error refusal -> return Error refusal
                | Ok() ->
                    let! slots =
                        scheduler.FindAvailableSlots(scopeId, req.ResourceId, req.Window, req.SlotDurationMinutes)

                    return Ok slots
            }
        DetectConflicts = fun booking -> scheduler.DetectConflicts(scopeId, booking)
        ExpandRecurrence = fun (booking, within) -> scheduler.ExpandRecurrence(scopeId, booking, within)
    }