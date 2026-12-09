using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Bookings and cancellations. Every write follows one order: claim (a row in <c>StudioBookings</c>
/// whose primary key refuses a second claim) -> Mindbody call -> record the result. An app that
/// re-sends a request therefore gets the earlier booking back instead of a second one.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(60);

    private readonly CatalogContext _db;
    private readonly StudioGateway _gateway;
    private readonly StudioReference _reference;
    private readonly StudioCatalogService _catalog;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, StudioGateway gateway, StudioReference reference,
        StudioCatalogService catalog, StudioClientService clients, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _reference = reference;
        _catalog = catalog;
        _clients = clients;
        _logger = logger;
    }

    // ================================================================== classes

    /// <summary>A shopper books a place in a class.</summary>
    public async Task<StudioBookingDto> BookClassAsync(string userName, int classId, DateTimeOffset? startTime, NewStudioClientDetails? details)
    {
        var shopper = await RequireShopperAsync(userName);
        var cls = await FindBookableClassAsync(classId, startTime);
        var client = await _clients.EnsureClientAsync(shopper, details);
        return await BookClassCoreAsync(shopper.Key, client.MindbodyClientId!, cls);
    }

    /// <summary>A front-desk operator places an existing studio client in any class of the timetable.</summary>
    public async Task<StudioBookingDto> BookClassForShopperAsync(string shopperName, int classId, DateTimeOffset? startTime)
    {
        var shopper = await _clients.FindShopperAsync(shopperName)
                      ?? throw StudioException.NotFound("There is no shopper '" + shopperName + "'.");
        var client = await _clients.GetActiveAsync(shopper.Key)
                     ?? throw StudioException.Conflict("This shopper is not a studio client yet; they create their studio account with their own first booking.");
        var cls = await FindBookableClassAsync(classId, startTime);
        return await BookClassCoreAsync(shopper.Key, client.MindbodyClientId!, cls);
    }

    private async Task<Class> FindBookableClassAsync(int classId, DateTimeOffset? startTime)
    {
        var zone = await _reference.GetZoneAsync();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateOnly from, to;
        if (startTime is { } s)
        {
            var d = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, zone).DateTime);
            (from, to) = (d, d);
        }
        else
        {
            (from, to) = (today, today.AddDays(90));
        }

        var (classes, truncated) = await _catalog.GetClassesAsync(from, to, [classId]);
        var cls = classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
        {
            if (truncated) throw StudioException.Unavailable("The timetable could not be read completely.");
            throw StudioException.NotFound("Class " + classId + " is not in the timetable" + (startTime is null ? " for the next 90 days." : " on that day."));
        }
        if (!StudioCatalogService.IsAttendable(cls, zone, now, out var reason))
            throw StudioException.Conflict(reason!);
        return cls;
    }

    private async Task<StudioBookingDto> BookClassCoreAsync(string key, string mindbodyClientId, Class cls)
    {
        var zone = await _reference.GetZoneAsync();
        var classId = cls.Id!.Value;
        var start = StudioReference.FromSiteLocal(cls.StartDateTime!.Value, zone);
        var end = StudioReference.FromSiteLocal(cls.EndDateTime!.Value, zone);

        var claim = await ClaimAsync(key, StudioBookingKind.Class, "class:" + classId, mindbodyClientId, row =>
        {
            row.MindbodyClassId = classId;
            row.StartTime = start;
            row.EndTime = end;
            row.Description = cls.ClassDescription?.Name;
        });
        if (claim.Existing is not null) return await ResolveExistingAsync(claim.Existing, zone);

        var row = claim.Row!;
        try
        {
            var response = await _gateway.CallAsync("AddClientToClass", (auth, ct) => _gateway.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    Body = new AddClientToClassRequest { ClientId = mindbodyClientId, ClassId = classId, SendEmail = false },
                }, cancellationToken: ct), write: true);

            var visit = response.Visit;
            if (visit?.Id is null || visit.WaitlistEntryId is not null)
            {
                // a place on a waiting list is not a booking
                await ReleaseAsync(row, claim.Fresh);
                throw StudioException.Conflict("The class is full; no place was booked.");
            }
            return await MarkBookedAsync(row, visit.Id.Value, zone);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // Mindbody may have booked it even though we did not hear: look before reporting anything.
            var found = await FindClassVisitAsync(mindbodyClientId, classId, start, zone);
            if (found is { } visitId) return await MarkBookedAsync(row, visitId, zone);
            if (found is null && _readSucceeded) { await ReleaseAsync(row, claim.Fresh); throw StudioException.Unavailable("The booking could not be completed; please try again."); }
            await SetStateAsync(row, StudioBookingState.Unknown);
            throw StudioException.Unavailable("We could not confirm the booking yet; try again in a moment and it will be settled.");
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, claim.Fresh); // Mindbody refused: nothing was booked
            throw;
        }
    }

    private bool _readSucceeded;

    private async Task<long?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start, TimeZoneInfo zone)
    {
        _readSucceeded = false;
        try
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
            var r = await _gateway.CallAsync("GetClientSchedule", (auth, ct) => _gateway.Client.ClientApi.GetClientSchedule(
                new GetClientScheduleOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestStartDate = StudioReference.DateRequest(day.AddDays(-1), zone),
                    RequestEndDate = StudioReference.DateRequest(day.AddDays(1), zone),
                    RequestIncludeWaitlistEntries = false,
                    RequestLimit = 200,
                }, cancellationToken: ct));
            _readSucceeded = true;
            var visit = (r.Visits ?? []).FirstOrDefault(v => v.ClassId == classId && !IsCancelled(v.AppointmentStatus) && v.LateCancelled != true);
            return visit?.Id;
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private static bool IsCancelled(AppointmentStatus? s) =>
        s is not null && (s == AppointmentStatus.Cancelled || s == AppointmentStatus.LateCancelled);

    // ================================================================== appointments

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, int sessionTypeId, int locationId,
        DateTimeOffset startTime, long? staffId, NewStudioClientDetails? details)
    {
        var shopper = await RequireShopperAsync(userName);
        var zone = await _reference.GetZoneAsync();

        var type = await _catalog.RequireSessionTypeAsync(sessionTypeId);
        if (type.Type is null || type.Type != Type1.Appointment)
            throw StudioException.BadRequest("Session type " + sessionTypeId + " is not a one-to-one session.");
        var length = type.DefaultTimeLength;
        if (length is null or <= 0)
            throw StudioException.Conflict("The session type has no default length.");

        var locations = await _reference.GetLocationsAsync();
        if (locations.Items.All(l => l.Id != locationId))
            throw locations.IsComplete
                ? StudioException.BadRequest("Location " + locationId + " is not a studio location.")
                : StudioException.Unavailable("The studio's locations could not be listed completely.");

        var wall = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(startTime, zone).DateTime, DateTimeKind.Unspecified);
        var start = StudioReference.FromSiteLocal(wall, zone);
        if (start <= DateTimeOffset.UtcNow) throw StudioException.Conflict("That time has already passed.");

        // the start must be one the studio offers: inside an availability of a trainer
        var staff = await FindAvailableStaffAsync(sessionTypeId, locationId, wall, staffId);

        var client = await _clients.EnsureClientAsync(shopper, details);
        var target = string.Create(CultureInfo.InvariantCulture, $"appt:{locationId}:{sessionTypeId}:{staff}:{wall:yyyyMMddTHHmm}");
        var end = start.AddMinutes(length.Value);

        var claim = await ClaimAsync(shopper.Key, StudioBookingKind.Appointment, target, client.MindbodyClientId!, row =>
        {
            row.StartTime = start;
            row.EndTime = end;
            row.Description = type.Name;
        });
        if (claim.Existing is not null) return await ResolveExistingAsync(claim.Existing, zone);

        var row = claim.Row!;
        try
        {
            var response = await _gateway.CallAsync("AddAppointment", (auth, ct) => _gateway.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = client.MindbodyClientId!,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staff,
                        StartDateTime = start,
                        EndDateTime = end,
                        StaffRequested = staffId is not null,
                        SendEmail = false,
                    },
                }, cancellationToken: ct), write: true);

            var id = response.Appointment?.Id;
            if (id is null) throw new StudioException(503, "The studio did not confirm the appointment.", outcomeUnknown: true);
            if (response.Appointment!.StartDateTime is { } booked && booked.DateTime != wall)
                _logger.LogError("studio appointment {Id} was booked for {Booked} but {Wanted} was asked", id, booked.DateTime, wall);
            return await MarkBookedAsync(row, id.Value, zone);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var found = await FindAppointmentAsync(client.MindbodyClientId!, sessionTypeId, locationId, staff, wall);
            if (found is { } appointmentId) return await MarkBookedAsync(row, appointmentId, zone);
            if (found is null && _readSucceeded) { await ReleaseAsync(row, claim.Fresh); throw StudioException.Unavailable("The booking could not be completed; please try again."); }
            await SetStateAsync(row, StudioBookingState.Unknown);
            throw StudioException.Unavailable("We could not confirm the booking yet; try again in a moment and it will be settled.");
        }
        catch (StudioException)
        {
            await ReleaseAsync(row, claim.Fresh);
            throw;
        }
    }

    private async Task<long> FindAvailableStaffAsync(int sessionTypeId, int locationId, DateTime wall, long? staffId)
    {
        var zone = await _reference.GetZoneAsync();
        var day = DateOnly.FromDateTime(wall);
        var (items, truncated, _) = await _gateway.PageAsync("GetBookableItems",
            (auth, limit, offset, ct) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestStartDate = StudioReference.DateRequest(day, zone),
                RequestEndDate = StudioReference.DateRequest(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Availabilities, r => r.PaginationResponse);

        var hit = items.FirstOrDefault(a =>
            a.Staff?.Id is not null && a.StartDateTime is not null &&
            a.StartDateTime.Value.DateTime <= wall &&
            wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime &&
            (staffId is null || a.Staff.Id == staffId));
        if (hit is null)
        {
            if (truncated) throw StudioException.Unavailable("The studio's availability could not be read completely.");
            throw StudioException.Conflict("No trainer is available at that time for that session.");
        }
        return hit.Staff!.Id!.Value;
    }

    private async Task<long?> FindAppointmentAsync(string clientId, int sessionTypeId, int locationId, long staffId, DateTime wall)
    {
        var zone = await _reference.GetZoneAsync();
        _readSucceeded = false;
        try
        {
            var day = DateOnly.FromDateTime(wall);
            var r = await _gateway.CallAsync("GetStaffAppointments", (auth, ct) => _gateway.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    RequestClientId = clientId,
                    RequestLocationIds = [locationId],
                    RequestStartDate = StudioReference.DateRequest(day, zone),
                    RequestEndDate = StudioReference.DateRequest(day, zone),
                    RequestLimit = 200,
                }, cancellationToken: ct));
            _readSucceeded = true;
            return (r.Appointments ?? []).FirstOrDefault(a =>
                a.SessionTypeId == sessionTypeId && a.StaffId == staffId && a.ClientId == clientId &&
                a.StartDateTime?.DateTime == wall && !IsCancelled(a.Status))?.Id;
        }
        catch (StudioException)
        {
            return null;
        }
    }

    private static bool IsCancelled(Status? s) => s is not null && (s == Status.Cancelled || s == Status.LateCancelled);

    // ================================================================== cancel

    public Task<StudioBookingDto> CancelClassBookingAsync(string userName, long bookingId) =>
        CancelAsync(userName, StudioBookingKind.Class, bookingId);

    public Task<StudioBookingDto> CancelAppointmentBookingAsync(string userName, long bookingId) =>
        CancelAsync(userName, StudioBookingKind.Appointment, bookingId);

    private async Task<StudioBookingDto> CancelAsync(string userName, string kind, long bookingId)
    {
        var shopper = await RequireShopperAsync(userName);
        var zone = await _reference.GetZoneAsync();

        // only the caller's own bookings are ever found: someone else's id looks like an unknown id
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.IdentityKey == shopper.Key && b.Kind == kind && b.MindbodyBookingId == bookingId);
        if (row is null) throw StudioException.NotFound("You have no such booking.");

        switch (row.State)
        {
            case StudioBookingState.Cancelled:
                return ToDto(row, zone); // a repeated cancel is still a success
            case StudioBookingState.Pending:
                throw StudioException.Conflict("That booking is still being made; try again in a moment.");
            case StudioBookingState.Cancelling:
                row = await WaitForStateAsync(row, StudioBookingState.Cancelled) ?? throw StudioException.Conflict("That booking is being cancelled; try again in a moment.");
                return ToDto(row, zone);
        }

        if (!await TryTransitionAsync(row, StudioBookingState.Cancelling))
        {
            var again = await WaitForStateAsync(row, StudioBookingState.Cancelled);
            if (again is not null) return ToDto(again, zone);
            throw StudioException.Conflict("That booking is being changed; try again in a moment.");
        }

        try
        {
            if (kind == StudioBookingKind.Class)
            {
                await _gateway.CallAsync("RemoveClientFromClass", (auth, ct) => _gateway.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = row.MindbodyClassId!.Value,
                            ClientId = row.MindbodyClientId,
                            SendEmail = false,
                        },
                    }, cancellationToken: ct), write: true);
            }
            else
            {
                await _gateway.CallAsync("UpdateAppointment", (auth, ct) => _gateway.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = auth,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, cancellationToken: ct), write: true);
            }
        }
        catch (StudioException ex) when (ex.AnsweredSuccess)
        {
            // Mindbody said it worked; only the echo of the cancelled booking was unreadable.
            _logger.LogInformation("studio cancel of {Target} succeeded; the answer body was unreadable", row.TargetKey);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var gone = await IsCancelledAtMindbodyAsync(row, zone);
            if (gone == true) { await SetStateAsync(row, StudioBookingState.Cancelled); return ToDto(row, zone); }
            if (gone == false) await SetStateAsync(row, StudioBookingState.Booked);
            else await SetStateAsync(row, StudioBookingState.Unknown);
            throw StudioException.Unavailable("We could not confirm the cancellation yet; try again in a moment.");
        }
        catch (StudioException)
        {
            await SetStateAsync(row, StudioBookingState.Booked); // refused: still booked
            throw;
        }

        await SetStateAsync(row, StudioBookingState.Cancelled);
        return ToDto(row, zone);
    }

    /// <summary>True: cancelled, false: still booked, null: could not tell.</summary>
    private async Task<bool?> IsCancelledAtMindbodyAsync(StudioBooking row, TimeZoneInfo zone)
    {
        try
        {
            if (row.Kind == StudioBookingKind.Class)
            {
                var start = row.StartTime ?? DateTimeOffset.UtcNow;
                var found = await FindClassVisitAsync(row.MindbodyClientId, row.MindbodyClassId!.Value, start, zone);
                return _readSucceeded ? found is null : null;
            }
            var r = await _gateway.CallAsync("GetStaffAppointments", (auth, ct) => _gateway.Client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = auth,
                    RequestAppointmentIds = [(int)row.MindbodyBookingId!.Value],
                    RequestClientId = row.MindbodyClientId,
                    RequestStartDate = StudioReference.DateRequest(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.StartTime ?? DateTimeOffset.UtcNow, zone).DateTime).AddDays(-1), zone),
                    RequestEndDate = StudioReference.DateRequest(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.StartTime ?? DateTimeOffset.UtcNow, zone).DateTime).AddDays(1), zone),
                }, cancellationToken: ct));
            var appointment = r.Appointments?.FirstOrDefault(a => a.Id == row.MindbodyBookingId);
            return appointment is null ? null : IsCancelled(appointment.Status);
        }
        catch (StudioException)
        {
            return null;
        }
    }

    // ================================================================== claims

    private sealed record ClaimResult(StudioBooking? Row, bool Fresh, StudioBooking? Existing);

    private async Task<ClaimResult> ClaimAsync(string key, string kind, string target, string mindbodyClientId, Action<StudioBooking> fill)
    {
        var row = new StudioBooking { IdentityKey = key, Kind = kind, TargetKey = target, State = StudioBookingState.Pending, MindbodyClientId = mindbodyClientId };
        fill(row);
        _db.StudioBookings.Add(row);
        try
        {
            await _db.SaveChangesAsync();
            return new ClaimResult(row, true, null);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // the store refused a second claim (the in-memory store throws ArgumentException)
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.FirstOrDefaultAsync(b => b.IdentityKey == key && b.Kind == kind && b.TargetKey == target);
        if (existing is null) throw StudioException.Conflict("That booking was just changed; please try again.");

        if (existing.State == StudioBookingState.Cancelled)
        {
            // booking again after a cancel: take the claim back
            fill(existing);
            existing.MindbodyClientId = mindbodyClientId;
            existing.MindbodyBookingId = null;
            if (await TryTransitionAsync(existing, StudioBookingState.Pending)) return new ClaimResult(existing, false, null);
            existing = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.IdentityKey == key && b.Kind == kind && b.TargetKey == target);
        }
        return new ClaimResult(null, false, existing);
    }

    private async Task<bool> TryTransitionAsync(StudioBooking row, string state)
    {
        row.State = state;
        row.Version++;
        row.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync();
            return false;
        }
    }

    private async Task SetStateAsync(StudioBooking row, string state)
    {
        for (var i = 0; i < 3; i++)
        {
            if (await TryTransitionAsync(row, state)) return;
        }
        _logger.LogError("could not record state {State} of studio booking {Target}", state, row.TargetKey);
    }

    private async Task<StudioBookingDto> MarkBookedAsync(StudioBooking row, long mindbodyId, TimeZoneInfo zone)
    {
        row.MindbodyBookingId = mindbodyId;
        await SetStateAsync(row, StudioBookingState.Booked);
        return ToDto(row, zone);
    }

    private async Task ReleaseAsync(StudioBooking row, bool fresh)
    {
        try
        {
            if (fresh)
            {
                var tracked = await _db.StudioBookings.FirstOrDefaultAsync(b => b.IdentityKey == row.IdentityKey && b.Kind == row.Kind && b.TargetKey == row.TargetKey);
                if (tracked is not null) { _db.StudioBookings.Remove(tracked); await _db.SaveChangesAsync(); }
            }
            else
            {
                await SetStateAsync(row, StudioBookingState.Cancelled);
            }
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "could not release studio booking claim {Target}", row.TargetKey);
        }
    }

    private async Task<StudioBooking?> WaitForStateAsync(StudioBooking row, string state)
    {
        var until = DateTime.UtcNow + WaitFor;
        while (DateTime.UtcNow < until && !_gateway.OutOfTime)
        {
            var now = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b =>
                b.IdentityKey == row.IdentityKey && b.Kind == row.Kind && b.TargetKey == row.TargetKey);
            if (now is null) return null;
            if (now.State == state) return now;
            await Task.Delay(300, _gateway.Deadline);
        }
        return null;
    }

    /// <summary>A second request for a booking that already has a row: replay, wait or settle it.</summary>
    private async Task<StudioBookingDto> ResolveExistingAsync(StudioBooking existing, TimeZoneInfo zone)
    {
        if (existing.State == StudioBookingState.Booked) return ToDto(existing, zone);

        if (existing.State == StudioBookingState.Cancelling)
            throw StudioException.Conflict("That booking is being cancelled; try again in a moment.");

        if (existing.State == StudioBookingState.Pending && DateTime.UtcNow - existing.UpdatedUtc < StaleClaim)
        {
            var done = await WaitForStateAsync(existing, StudioBookingState.Booked);
            if (done is not null) return ToDto(done, zone); // the first request finished: same answer for the retry
            throw StudioException.Conflict("That booking is being made; try again in a moment.");
        }

        // Unknown, or a claim whose request is long gone: ask Mindbody what happened
        var tracked = await _db.StudioBookings.FirstAsync(b => b.IdentityKey == existing.IdentityKey && b.Kind == existing.Kind && b.TargetKey == existing.TargetKey);
        long? id;
        if (tracked.Kind == StudioBookingKind.Class)
        {
            id = await FindClassVisitAsync(tracked.MindbodyClientId, tracked.MindbodyClassId!.Value, tracked.StartTime ?? DateTimeOffset.UtcNow, zone);
        }
        else
        {
            var parts = tracked.TargetKey.Split(':');
            var wall = DateTime.ParseExact(parts[4], "yyyyMMddTHHmm", CultureInfo.InvariantCulture);
            id = await FindAppointmentAsync(tracked.MindbodyClientId, int.Parse(parts[2], CultureInfo.InvariantCulture),
                int.Parse(parts[1], CultureInfo.InvariantCulture), long.Parse(parts[3], CultureInfo.InvariantCulture), wall);
        }
        if (id is { } found) return await MarkBookedAsync(tracked, found, zone);
        if (_readSucceeded)
        {
            await ReleaseAsync(tracked, fresh: true);
            throw StudioException.Conflict("The earlier attempt did not complete; please book again.");
        }
        throw StudioException.Unavailable("We could not confirm the earlier attempt yet; try again in a moment.");
    }

    // ================================================================== helpers

    private async Task<StudioClientService.Shopper> RequireShopperAsync(string userName) =>
        await _clients.FindShopperAsync(userName) ?? throw StudioException.NotFound("Your account was not found.");

    private static StudioBookingDto ToDto(StudioBooking row, TimeZoneInfo zone) => new()
    {
        BookingId = row.MindbodyBookingId,
        Kind = row.Kind,
        ClassId = row.MindbodyClassId,
        Description = row.Description,
        StartTime = row.StartTime is { } s ? TimeZoneInfo.ConvertTime(s, zone) : null,
        EndTime = row.EndTime is { } e ? TimeZoneInfo.ConvertTime(e, zone) : null,
        Status = row.State == StudioBookingState.Cancelled ? "Cancelled" : "Booked",
    };
}
