module ToolUp.Scheduling.Tests.SchedulingAuthorizationTests

open System
open System.Diagnostics
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Jobs
open ToolUp.Scheduling.SchedulingTypes
open ToolUp.Scheduling.SchedulingApi
open ToolUp.Scheduling.IBookingScheduler
open ToolUp.Scheduling.BookingScheduler
open ToolUp.Scheduling.SchedulingApiHandler
open ToolUp.Scheduling.Tests.InProcess.InMemoryEntityStore
open ToolUp.Scheduling.Tests.InProcess.InMemoryEventStore

// ─── A booking is changed only by its owner or an admin ──────────────
//
// The scheduling API, driven through its handler as a request reaches
// it: a member of one team scope against another member's booking and
// the scope's resources; two bookings racing for one slot; a slot search
// over a window no deployment should walk.

let private teamId = "team-sched"

let private scope: StorageScope = {
    ScopeId = teamId
    Container = $"team-{teamId}"
    Persist = true
}

let private roles =
    Map.ofList [ "alice", TeamRole.Member; "bob", TeamRole.Member; "ada", TeamRole.Admin ]

let private teamStore: ITeamStore =
    { new ITeamStore with
        member _.GetMemberRole(_, UserId userId) = async { return Map.tryFind userId roles }
        member _.ListTeams() = failwith "not used"
        member _.GetTeam _ = failwith "not used"
        member _.CreateTeam(_, _) = failwith "not used"
        member _.DeleteTeam _ = failwith "not used"
        member _.AddMember(_, _, _) = failwith "not used"
        member _.RemoveMember(_, _) = failwith "not used"
        member _.ChangeMemberRole(_, _, _) = failwith "not used"
        member _.GetTeamsForUser _ = failwith "not used"
        member _.GetTeamMembers _ = failwith "not used"
        member _.GetActiveTeam _ = failwith "not used"
        member _.SetActiveTeam(_, _) = failwith "not used"
        member _.SetArchived(_, _) = failwith "not used"
        member _.PurgeTeam _ = failwith "not used"
        member _.PurgeUser _ = failwith "not used"
    }

let private services =
    ServiceCollection().AddSingleton<ITeamStore>(teamStore).BuildServiceProvider()

/// The API as team member `userId` reaches it.
let private apiAs (scheduler: IBookingScheduler) (userId: string) : ISchedulingApi =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services

    AccessContext.stamp ctx.Items {
        AccessContexts.teamMember userId teamId with
            StorageScope = Some scope
    }

    schedulingApi scheduler ctx

let private utc (d: int) (h: int) =
    DateTimeOffset(2026, 6, d, h, 0, 0, TimeSpan.Zero)

let private resource: BookableResource = {
    Id = "room-1"
    Type = ResourceTypeName
    Version = 0
    ResourceType = "Room"
    DisplayName = "Room 1"
    Timezone = "UTC"
    DefaultAvailability = [
        {
            DayOfWeek = None
            StartTime = TimeOnly(9, 0)
            EndTime = TimeOnly(17, 0)
            EffectiveFrom = None
            EffectiveTo = None
        }
    ]
    Metadata = Map.empty
}

let private request (start: DateTimeOffset) : Booking = {
    Id = "client-chosen"
    Type = BookingTypeName
    Version = 7
    ResourceId = resource.Id
    Title = "stand-up"
    StartUtc = start
    EndUtc = start.AddHours 1.0
    Status = Confirmed
    BookedBy = "someone-else"
    BookedFor = None
    Recurrence = None
    ParentBookingId = None
    Metadata = Map.empty
}

/// A scheduler over in-memory stores, the resource registered by the admin.
let private schedulerOver (entityStore: IEntityStore) = async {
    let scheduler =
        BookingScheduler(entityStore, InMemoryEventStore()) :> IBookingScheduler

    let! registered = (apiAs scheduler "ada").RegisterResource resource
    Expect.equal registered (Ok()) "the admin registers the resource"
    return scheduler
}

let private bookAs scheduler userId start = async {
    match! (apiAs scheduler userId).Book(request start) with
    | Ok booking -> return booking
    | Error e -> return failtestf "%s could not book: %A" userId e
}

let private isNotPermitted (result: Result<'T, SchedulingError>) =
    match result with
    | Error(NotPermitted _) -> true
    | _ -> false

/// An `IEntityStore` whose `Save` yields for `delay` before it writes, so
/// two writers that check and then save overlap the way two requests on
/// two threads do.
type private SlowSaveEntityStore(inner: IEntityStore, delay: int) =
    interface IEntityStore with
        member _.Save<'T>(scopeId, actor, entity: 'T) = async {
            do! Async.Sleep delay
            return! inner.Save<'T>(scopeId, actor, entity)
        }

        member _.SaveIfVersion<'T>(scopeId, actor, entity: 'T, expected) =
            inner.SaveIfVersion<'T>(scopeId, actor, entity, expected)

        member _.Get<'T>(scopeId, entityType, entityId) =
            inner.Get<'T>(scopeId, entityType, entityId)

        member _.GetVersion<'T>(scopeId, entityType, entityId, version) =
            inner.GetVersion<'T>(scopeId, entityType, entityId, version)

        member _.ListVersions<'T>(scopeId, entityType, entityId) =
            inner.ListVersions<'T>(scopeId, entityType, entityId)

        member _.Delete(scopeId, actor, entityType, entityId) =
            inner.Delete(scopeId, actor, entityType, entityId)

        member _.DeleteIfVersion(scopeId, actor, entityType, entityId, expected) =
            inner.DeleteIfVersion(scopeId, actor, entityType, entityId, expected)

        member _.FindByIndex<'T>(scopeId, entityType, indexName, value) =
            inner.FindByIndex<'T>(scopeId, entityType, indexName, value)

        member _.Count(scopeId, entityType) = inner.Count(scopeId, entityType)

        member _.ListAll<'T>(scopeId, entityType, skip, take) =
            inner.ListAll<'T>(scopeId, entityType, skip, take)

        member _.Query<'T>(scopeId, query) = inner.Query<'T>(scopeId, query)

let private identityTests =
    testList "the server sets a new booking's identity" [
        testAsync "Book ignores the client's Id, BookedBy and Version" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let! booked = bookAs scheduler "alice" (utc 1 10)

            Expect.notEqual booked.Id "client-chosen" "the server mints the id"
            Expect.equal booked.BookedBy "alice" "the caller is the booker"
            Expect.equal booked.Version 1 "the store's first version"
        }

        testAsync "Book cannot overwrite an existing booking by reusing its Id" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let! alices = bookAs scheduler "alice" (utc 1 10)

            let! bobs =
                (apiAs scheduler "bob").Book {
                    request (utc 1 13) with
                        Id = alices.Id
                }

            match bobs with
            | Ok b -> Expect.notEqual b.Id alices.Id "a new booking, not an overwrite"
            | Error e -> failtestf "bob's booking failed: %A" e

            let! kept = scheduler.GetBooking(teamId, alices.Id)
            Expect.equal (kept |> Option.map _.StartUtc) (Some alices.StartUtc) "alice's booking is untouched"
            Expect.equal (kept |> Option.map _.BookedBy) (Some "alice") "and still hers"
        }
    ]

let private ownershipTests =
    testList "a booking is changed only by its owner or an admin" [
        testAsync "a member cannot cancel, reschedule or no-show another member's booking" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let! alices = bookAs scheduler "alice" (utc 1 10)
            let bob = apiAs scheduler "bob"

            let! cancel = bob.Cancel(alices.Id, "mine now")

            let! reschedule =
                bob.Reschedule {
                    Id = alices.Id
                    NewStart = utc 1 14
                    NewEnd = utc 1 15
                }

            let! noShow = bob.MarkNoShow alices.Id

            Expect.isTrue (isNotPermitted cancel) $"cancel refused: %A{cancel}"
            Expect.isTrue (isNotPermitted reschedule) $"reschedule refused: %A{reschedule}"
            Expect.isTrue (isNotPermitted noShow) $"no-show refused: %A{noShow}"

            let! kept = scheduler.GetBooking(teamId, alices.Id)
            Expect.equal kept (Some alices) "alice's booking is unchanged"
        }

        testAsync "the owner changes its own booking" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let! alices = bookAs scheduler "alice" (utc 1 10)
            let alice = apiAs scheduler "alice"

            let! moved =
                alice.Reschedule {
                    Id = alices.Id
                    NewStart = utc 1 14
                    NewEnd = utc 1 15
                }

            Expect.isOk moved "the owner reschedules"
            let! cancelled = alice.Cancel(alices.Id, "no longer needed")
            Expect.equal cancelled (Ok()) "the owner cancels"
        }

        testAsync "an admin changes another member's booking" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let! alices = bookAs scheduler "alice" (utc 1 10)
            let! noShow = (apiAs scheduler "ada").MarkNoShow alices.Id
            Expect.equal noShow (Ok()) "an admin marks the no-show"
        }

        testAsync "a member cannot define a resource or its availability" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let bob = apiAs scheduler "bob"

            let! register =
                bob.RegisterResource {
                    resource with
                        DefaultAvailability = []
                }

            let exc: AvailabilityException = {
                Id = "closed"
                Type = ExceptionTypeName
                Version = 0
                ResourceId = resource.Id
                Date = DateOnly(2026, 6, 1)
                Kind = FullDay
                StartTime = None
                EndTime = None
                Reason = Some "bob says so"
            }

            let! add = bob.AddAvailabilityException exc
            let! remove = bob.RemoveAvailabilityException "closed"

            Expect.isTrue (isNotPermitted register) $"register refused: %A{register}"
            Expect.isTrue (isNotPermitted add) $"add exception refused: %A{add}"
            Expect.isTrue (isNotPermitted remove) $"remove exception refused: %A{remove}"

            let! kept = scheduler.GetResource(teamId, resource.Id)
            Expect.equal (kept |> Option.map _.DefaultAvailability) (Some resource.DefaultAvailability) "unchanged"

            let! adds = (apiAs scheduler "ada").AddAvailabilityException exc
            Expect.equal adds (Ok()) "an admin adds the exception"
        }
    ]

let private concurrencyTests =
    testList "detect-then-save runs under the resource's lock" [
        testAsync "two concurrent bookings for one slot produce one booking and one conflict" {
            let! scheduler = schedulerOver (SlowSaveEntityStore(InMemoryEntityStore(), 50))

            let! results =
                [ "alice"; "bob" ]
                |> List.map (fun user -> (apiAs scheduler user).Book(request (utc 2 10)))
                |> Async.Parallel

            let booked = results |> Array.filter Result.isOk

            let conflicted =
                results
                |> Array.filter (function
                    | Error(Conflicts _) -> true
                    | _ -> false)

            Expect.equal booked.Length 1 $"one booking: %A{results}"
            Expect.equal conflicted.Length 1 $"one conflict: %A{results}"

            let! onResource = scheduler.ListBookings(teamId, resource.Id, { Start = utc 2 0; End = utc 3 0 })
            Expect.equal onResource.Length 1 "one booking persisted"
        }
    ]

let private slotSearchTests =
    testList "the slot search is bounded" [
        testAsync "a search across the whole calendar is refused quickly" {
            let! scheduler = schedulerOver (InMemoryEntityStore())
            let watch = Stopwatch.StartNew()

            let! result =
                (apiAs scheduler "bob").FindAvailableSlots {
                    ResourceId = resource.Id
                    Window = {
                        Start = DateTimeOffset.MinValue
                        End = DateTimeOffset.MaxValue
                    }
                    SlotDurationMinutes = 1
                }

            watch.Stop()

            match result with
            | Error(WindowTooWide(_, maxDays)) ->
                Expect.equal maxDays SlotSearchLimits.defaults.MaxWindowDays "the stated cap"
            | other -> failtestf "expected WindowTooWide, got %A" other

            Expect.isLessThan watch.ElapsedMilliseconds 1000L "refused before any slot is computed"
        }

        testAsync "a window of too many candidate slots is refused" {
            let! scheduler = schedulerOver (InMemoryEntityStore())

            let! result =
                (apiAs scheduler "bob").FindAvailableSlots {
                    ResourceId = resource.Id
                    Window = { Start = utc 1 0; End = utc 30 0 }
                    SlotDurationMinutes = 1
                }

            match result with
            | Error(TooManySlots(requested, maxSlots)) ->
                Expect.equal maxSlots SlotSearchLimits.defaults.MaxSlots "the stated cap"
                Expect.isGreaterThan requested (int64 maxSlots) "names what was asked"
            | other -> failtestf "expected TooManySlots, got %A" other
        }

        testAsync "a search within the limits answers its slots" {
            let! scheduler = schedulerOver (InMemoryEntityStore())

            let! result =
                (apiAs scheduler "bob").FindAvailableSlots {
                    ResourceId = resource.Id
                    Window = { Start = utc 1 0; End = utc 2 0 }
                    SlotDurationMinutes = 60
                }

            // A whole day: the 23:00–00:00 candidate ends at midnight and
            // stays outside the 09:00–17:00 window.
            match result with
            | Ok slots -> Expect.equal slots.Length 8 "09:00 to 17:00 in hour slots"
            | Error e -> failtestf "refused: %A" e
        }

        testAsync "the seam refuses an unbounded search from a direct caller" {
            let! scheduler = schedulerOver (InMemoryEntityStore())

            let! outcome =
                scheduler.FindAvailableSlots(
                    teamId,
                    resource.Id,
                    {
                        Start = DateTimeOffset.MinValue
                        End = DateTimeOffset.MaxValue
                    },
                    1
                )
                |> Async.Catch

            match outcome with
            | Choice2Of2(:? ArgumentOutOfRangeException) -> ()
            | other -> failtestf "expected ArgumentOutOfRangeException, got %A" other
        }
    ]

let tests =
    testList "Scheduling authorization (forge#1307)" [
        identityTests
        ownershipTests
        concurrencyTests
        slotSearchTests
    ]