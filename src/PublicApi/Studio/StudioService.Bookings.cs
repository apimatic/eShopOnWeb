using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public partial class StudioService
{
    private const int MaxTrainerAttempts = 5;

    private static DateTimeOffset AsSite(TimeZoneInfo zone, DateTime utc)
        => TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);

    // ================================================================ classes

    /// <summary>Books a place in a class. A repeat of the same request answers the same success.</summary>
    public async Task<StudioBookingResponse> BookClassAsync(Guid correlationId, string userName, int classId,
        FirstBookingDetails? details, bool staff, CancellationToken ct)
    {
        var client = await EnsureClientAsync(userName, details, ct);
        var zone = await ZoneAsync(ct);
        var cls = await FindClassAsync(classId, client.MindbodyClientId, staff, ct);
        if (!staff && !IsVisible(cls))
            throw StudioException.NotFound("There is no such class on the timetable.");

        var start = SiteClock.FromOffsetless(zone, cls.StartDateTime!.Value);
        var end = SiteClock.FromOffsetless(zone, cls.EndDateTime!.Value);

        var (row, done) = await ClaimClassBookingAsync(KeyOf(userName), classId, client.MindbodyClientId!, start, end, ct);
        if (done)
            return ClassResponse(correlationId, zone, row, "booked");

        if (start <= DateTimeOffset.UtcNow)
        {
            await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
            throw StudioException.Conflict("This class has already started.");
        }

        if (cls.IsEnrolled != true)
        {
            var left = cls.MaxCapacity is null ? int.MaxValue : cls.MaxCapacity.Value - (cls.TotalBooked ?? 0);
            if (!staff && left <= 0)
            {
                await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
                throw StudioException.Conflict("This class is full.");
            }

            try
            {
                var visit = await _gateway.WriteAsync((token, c) => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = Site,
                    Authorization = token,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = client.MindbodyClientId!,
                        ClassId = classId,
                        RequirePayment = false,
                        Waitlist = false,
                        BookAsDropIn = true,   // never enrol the client in a whole course by accident
                        SendEmail = false
                    }
                }, cancellationToken: c), ct);

                if (visit.Visit?.WaitlistEntryId is not null)
                {
                    await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
                    throw StudioException.Conflict("This class is full.");
                }
            }
            catch (StudioException)
            {
                // The studio refused (full, no payment option, double booking...): the claim is released.
                if (row.State == StudioClassBooking.Claiming)
                    await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
                throw;
            }
            catch (OutcomeUnknownException ex)
            {
                // The studio may have booked: look, and settle here rather than reporting a failure.
                if (await IsEnrolledAsync(classId, client.MindbodyClientId!, start, zone, ct) != true)
                {
                    _logger.LogError(ex, "Booking class {ClassId} has an unknown outcome; claim kept for reconciliation", classId);
                    throw new StudioException(504, "The studio did not confirm the booking yet. Please try again.", ex);
                }
            }
        }

        await SetClassStateAsync(row, StudioClassBooking.Booked, ct);
        return ClassResponse(correlationId, zone, row, "booked");
    }

    private StudioBookingResponse ClassResponse(Guid correlationId, TimeZoneInfo zone, StudioClassBooking row, string status)
        => new(correlationId)
        {
            BookingId = row.BookingId,
            Status = status,
            ClassId = row.MindbodyClassId,
            StartTime = AsSite(zone, row.StartUtc),
            EndTime = AsSite(zone, row.EndUtc)
        };

    private async Task SetClassStateAsync(StudioClassBooking row, int state, CancellationToken ct)
    {
        row.State = state;
        row.ClaimedAtUtc = DateTime.UtcNow;
        row.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("Another request is changing this booking. Please try again.");
        }
    }

    /// <summary>
    /// Takes the booking claim. The primary key (identity, class) refuses a second concurrent claim.
    /// Returns done=true when the shopper already holds the place.
    /// </summary>
    private async Task<(StudioClassBooking Row, bool Done)> ClaimClassBookingAsync(
        string key, int classId, string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + WaitForOtherCaller;
        while (true)
        {
            var row = await _db.StudioClassBookings.FirstOrDefaultAsync(b => b.IdentityKey == key && b.MindbodyClassId == classId, ct);
            if (row is null)
            {
                var claim = new StudioClassBooking
                {
                    IdentityKey = key,
                    MindbodyClassId = classId,
                    BookingId = Guid.NewGuid().ToString("N"),
                    MindbodyClientId = clientId,
                    State = StudioClassBooking.Claiming,
                    StartUtc = start.UtcDateTime,
                    EndUtc = end.UtcDateTime,
                    ClaimedAtUtc = DateTime.UtcNow
                };
                _db.StudioClassBookings.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (claim, false);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();   // lost the race: look at the winner's row
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioClassBooking.Booked:
                    return (row, true);

                case StudioClassBooking.Cancelled:
                    // Booking again after a cancellation is a new booking with a new id.
                    row.BookingId = Guid.NewGuid().ToString("N");
                    row.MindbodyClientId = clientId;
                    row.StartUtc = start.UtcDateTime;
                    row.EndUtc = end.UtcDateTime;
                    row.State = StudioClassBooking.Claiming;
                    row.ClaimedAtUtc = DateTime.UtcNow;
                    row.Version++;
                    if (await TrySaveAsync(ct)) return (row, false);
                    continue;

                default:   // Claiming or Cancelling: another request is on it
                    if (DateTime.UtcNow - row.ClaimedAtUtc > StaleClaim)
                    {
                        // Its request is gone: take over. The studio is asked before anything is sent again.
                        row.State = StudioClassBooking.Claiming;
                        row.ClaimedAtUtc = DateTime.UtcNow;
                        row.Version++;
                        if (await TrySaveAsync(ct)) return (row, false);
                        continue;
                    }
                    if (DateTime.UtcNow >= deadline)
                        throw StudioException.Conflict("This booking is still being processed. Please try again in a moment.");
                    await Task.Delay(300, ct);
                    _db.ChangeTracker.Clear();
                    continue;
            }
        }
    }

    private async Task<bool> TrySaveAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>Whether the studio has this client in the class; null when it cannot tell.</summary>
    private async Task<bool?> IsEnrolledAsync(int classId, string clientId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var (classes, truncated) = await WalkAsync<MindbodyPublicApi.Models.Class>(async (token, offset, c) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = SiteClock.StartOfDay(zone, day.AddDays(-1)),
                RequestEndDateTime = SiteClock.StartOfDay(zone, day.AddDays(1)),
                RequestClassIds = [classId],
                RequestClientId = clientId,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var cls = classes.FirstOrDefault(x => x.Id == classId);
        if (cls is null) return truncated ? null : false;   // gone from the timetable (cancelled): nobody is enrolled
        return cls.IsEnrolled == true;
    }

    /// <summary>Cancels the shopper's own class booking. Cancelling again answers the same success.</summary>
    public async Task<StudioBookingResponse> CancelClassBookingAsync(Guid correlationId, string userName, string bookingId, CancellationToken ct)
    {
        var key = KeyOf(userName);
        var zone = await ZoneAsync(ct);
        var deadline = DateTime.UtcNow + WaitForOtherCaller;
        StudioClassBooking row;
        while (true)
        {
            row = await _db.StudioClassBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId && b.IdentityKey == key, ct)
                  ?? throw StudioException.NotFound("There is no such booking.");

            if (row.State == StudioClassBooking.Cancelled)
                return ClassResponse(correlationId, zone, row, "cancelled");
            if (row.State == StudioClassBooking.Claiming && DateTime.UtcNow - row.ClaimedAtUtc <= StaleClaim)
                throw StudioException.Conflict("This booking is still being confirmed. Please try again in a moment.");
            if (row.State == StudioClassBooking.Cancelling && DateTime.UtcNow - row.ClaimedAtUtc <= StaleClaim)
            {
                if (DateTime.UtcNow >= deadline)
                    throw StudioException.Conflict("This booking is being cancelled. Please try again in a moment.");
                await Task.Delay(300, ct);
                _db.ChangeTracker.Clear();
                continue;
            }

            row.State = StudioClassBooking.Cancelling;   // the claim on the cancellation
            row.ClaimedAtUtc = DateTime.UtcNow;
            row.Version++;
            if (await TrySaveAsync(ct)) break;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc));
        try
        {
            // Not enrolled any more (an earlier attempt, or the studio's own staff): nothing left to cancel.
            if (await IsEnrolledAsync(row.MindbodyClassId, row.MindbodyClientId, start, zone, ct) == false)
            {
                await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
                return ClassResponse(correlationId, zone, row, "cancelled");
            }

            if (start <= DateTimeOffset.UtcNow)
                throw StudioException.Conflict("This class has already started and can no longer be cancelled.");

            await _gateway.WriteAsync((token, c) => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClassId = row.MindbodyClassId,
                    ClientId = row.MindbodyClientId,
                    SendEmail = false
                }
            }, cancellationToken: c), ct);
        }
        catch (StudioException ex)
        {
            // Refused: if the place is gone anyway the shopper has what they asked for.
            if (ex.StatusCode == 409 || ex.StatusCode == 400 || ex.StatusCode == 404)
            {
                bool? enrolled = null;
                try { enrolled = await IsEnrolledAsync(row.MindbodyClassId, row.MindbodyClientId, start, zone, ct); }
                catch (StudioException) { /* cannot tell: keep the refusal */ }
                if (enrolled == false)
                {
                    await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
                    return ClassResponse(correlationId, zone, row, "cancelled");
                }
            }
            await SetClassStateAsync(row, StudioClassBooking.Booked, ct);
            throw;
        }
        catch (OutcomeUnknownException ex)
        {
            if (await IsEnrolledAsync(row.MindbodyClassId, row.MindbodyClientId, start, zone, ct) != false)
            {
                _logger.LogError(ex, "Cancelling class booking {BookingId} has an unknown outcome", bookingId);
                throw new StudioException(504, "The studio did not confirm the cancellation yet. Please try again.", ex);
            }
        }

        await SetClassStateAsync(row, StudioClassBooking.Cancelled, ct);
        return ClassResponse(correlationId, zone, row, "cancelled");
    }

    // ================================================================ appointments

    private StudioBookingResponse AppointmentResponse(Guid correlationId, TimeZoneInfo zone, StudioAppointmentBooking row, string status)
        => new(correlationId)
        {
            BookingId = row.BookingId,
            Status = status,
            SessionTypeId = row.SessionTypeId,
            StartTime = AsSite(zone, row.StartUtc),
            EndTime = AsSite(zone, row.EndUtc)
        };

    private async Task SetAppointmentStateAsync(StudioAppointmentBooking row, int state, CancellationToken ct)
    {
        row.State = state;
        row.ClaimedAtUtc = DateTime.UtcNow;
        row.Version++;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw StudioException.Conflict("Another request is changing this booking. Please try again.");
        }
    }

    public async Task<StudioBookingResponse> BookAppointmentAsync(Guid correlationId, string userName,
        AppointmentBookingRequest request, CancellationToken ct)
    {
        var client = await EnsureClientAsync(userName, request, ct);
        var zone = await ZoneAsync(ct);
        var type = await FindSessionTypeAsync(request.SessionTypeId, ct);
        var length = SessionLength(type);

        var start = TimeZoneInfo.ConvertTime(request.StartTime, zone);
        if (start <= DateTimeOffset.UtcNow)
            throw StudioException.BadRequest("startTime is in the past.");
        var grid = await GridAsync(request.SessionTypeId, ct);
        if (start.Second != 0 || !grid.Contains(new TimeOnly(start.Hour, start.Minute)))
            throw StudioException.BadRequest("startTime is not one of the session times offered for this session type.");
        var end = start.AddMinutes(length);

        var day = DateOnly.FromDateTime(start.DateTime);
        var offers = await WalkAllAsync<Availability>(async (token, offset, c) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = [request.SessionTypeId],
                RequestStartDate = SiteClock.StartOfDay(zone, day),
                RequestEndDate = SiteClock.StartOfDay(zone, day),
                RequestStaffIds = request.StaffId is null ? null : [request.StaffId.Value],
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

        var candidates = offers
            .Where(a => a.StartDateTime is not null && a.EndDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
            .Where(a => request.StaffId is null || a.Staff!.Id == request.StaffId)
            .Where(a => a.StartDateTime!.Value <= start && end <= a.EndDateTime!.Value
                        && (a.BookableEndDateTime is null || start <= a.BookableEndDateTime.Value))
            .GroupBy(a => a.Staff!.Id!.Value)
            .OrderBy(g => g.Key)
            .Select(g => g.First())
            .Take(MaxTrainerAttempts)
            .ToList();
        _logger.LogInformation("{Offers} bookable windows, {Candidates} trainers can take {Start:O}", offers.Count, candidates.Count, start);
        if (candidates.Count == 0)
            throw StudioException.Conflict("No trainer is free at that time.");

        var first = candidates[0];
        var (row, done) = await ClaimAppointmentAsync(KeyOf(userName), request.SessionTypeId, start, end,
            client.MindbodyClientId!, first.Staff!.Id!.Value, first.Location!.Id!.Value, ct);
        if (done)
            return AppointmentResponse(correlationId, zone, row, "booked");

        try
        {
            // The studio is asked first, so a retry after an unknown outcome never books twice.
            var already = await FindAppointmentAsync(client.MindbodyClientId!, request.SessionTypeId, start, zone, ct);
            if (already is not null)
            {
                row.MindbodyAppointmentId = already.Id;
                if (already.StaffId is { } staffId) row.StaffId = staffId;
            }
            else
            {
                StudioException? refusal = null;
                foreach (var offer in candidates)
                {
                    try
                    {
                        var added = await _gateway.WriteAsync((token, c) => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                        {
                            SiteId = Site,
                            Authorization = token,
                            Body = new AddAppointmentRequest
                            {
                                ClientId = client.MindbodyClientId!,
                                LocationId = offer.Location!.Id!.Value,
                                SessionTypeId = request.SessionTypeId,
                                StaffId = offer.Staff!.Id!.Value,
                                StartDateTime = start,
                                EndDateTime = end,
                                StaffRequested = request.StaffId is not null,
                                ApplyPayment = false,
                                SendEmail = false
                            }
                        }, cancellationToken: c), ct);
                        row.MindbodyAppointmentId = added.Appointment?.Id;
                        row.StaffId = offer.Staff.Id!.Value;
                        row.LocationId = offer.Location.Id!.Value;
                        refusal = null;
                        break;
                    }
                    catch (StudioException ex) when (ex.StatusCode == 400)
                    {
                        // This trainer cannot take it after all (a booking or break the list does not show): try the next one.
                        refusal = ex;
                    }
                }
                if (refusal is not null)
                    throw new StudioException(409, "No trainer could take that time. Please choose another time.", refusal);
            }
        }
        catch (StudioException)
        {
            if (row.State == StudioAppointmentBooking.Claiming)
                await SetAppointmentStateAsync(row, StudioAppointmentBooking.Cancelled, ct);
            throw;
        }
        catch (OutcomeUnknownException ex)
        {
            var found = await FindAppointmentAsync(client.MindbodyClientId!, request.SessionTypeId, start, zone, ct);
            if (found is null)
            {
                _logger.LogError(ex, "Booking appointment has an unknown outcome; claim kept for reconciliation");
                throw new StudioException(504, "The studio did not confirm the booking yet. Please try again.", ex);
            }
            row.MindbodyAppointmentId = found.Id;
        }

        await SetAppointmentStateAsync(row, StudioAppointmentBooking.Booked, ct);
        return AppointmentResponse(correlationId, zone, row, "booked");
    }

    private async Task<(StudioAppointmentBooking Row, bool Done)> ClaimAppointmentAsync(
        string key, int sessionTypeId, DateTimeOffset start, DateTimeOffset end, string clientId, long staffId, int locationId, CancellationToken ct)
    {
        var startUtc = start.UtcDateTime;
        var deadline = DateTime.UtcNow + WaitForOtherCaller;
        while (true)
        {
            var row = await _db.StudioAppointmentBookings.FirstOrDefaultAsync(
                b => b.IdentityKey == key && b.SessionTypeId == sessionTypeId && b.StartUtc == startUtc, ct);
            if (row is null)
            {
                var claim = new StudioAppointmentBooking
                {
                    IdentityKey = key,
                    SessionTypeId = sessionTypeId,
                    StartUtc = startUtc,
                    EndUtc = end.UtcDateTime,
                    BookingId = Guid.NewGuid().ToString("N"),
                    MindbodyClientId = clientId,
                    StaffId = staffId,
                    LocationId = locationId,
                    State = StudioAppointmentBooking.Claiming,
                    ClaimedAtUtc = DateTime.UtcNow
                };
                _db.StudioAppointmentBookings.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (claim, false);
                }
                catch (DbUpdateException)
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioAppointmentBooking.Booked:
                    return (row, true);

                case StudioAppointmentBooking.Cancelled:
                    row.BookingId = Guid.NewGuid().ToString("N");
                    row.MindbodyClientId = clientId;
                    row.MindbodyAppointmentId = null;
                    row.EndUtc = end.UtcDateTime;
                    row.StaffId = staffId;
                    row.LocationId = locationId;
                    row.State = StudioAppointmentBooking.Claiming;
                    row.ClaimedAtUtc = DateTime.UtcNow;
                    row.Version++;
                    if (await TrySaveAsync(ct)) return (row, false);
                    continue;

                default:
                    if (DateTime.UtcNow - row.ClaimedAtUtc > StaleClaim)
                    {
                        row.State = StudioAppointmentBooking.Claiming;
                        row.ClaimedAtUtc = DateTime.UtcNow;
                        row.Version++;
                        if (await TrySaveAsync(ct)) return (row, false);
                        continue;
                    }
                    if (DateTime.UtcNow >= deadline)
                        throw StudioException.Conflict("This booking is still being processed. Please try again in a moment.");
                    await Task.Delay(300, ct);
                    _db.ChangeTracker.Clear();
                    continue;
            }
        }
    }

    /// <summary>The client's live (not cancelled) appointment of a session type at an instant, if any.</summary>
    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var found = await WalkAllAsync<Appointment>(async (token, offset, c) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.StartOfDay(zone, day.AddDays(-1)),
                RequestEndDate = SiteClock.StartOfDay(zone, day.AddDays(1)),
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);

        return found.FirstOrDefault(a => a.SessionTypeId == sessionTypeId && a.StartDateTime is not null
            && IsLive(a) && SameInstant(a.StartDateTime.Value, start));
    }

    private static bool IsLive(Appointment a)
        => a.Status is null || (a.Status != Status.Cancelled && a.Status != Status.LateCancelled);

    // The studio reports appointment times as UTC wall-clock without an offset (the SDK stamps its own machine offset on them).
    private static bool SameInstant(DateTimeOffset reported, DateTimeOffset start)
        => new DateTimeOffset(DateTime.SpecifyKind(reported.DateTime, DateTimeKind.Utc)) == start;

    private async Task<Appointment?> FindAppointmentByIdAsync(string clientId, long appointmentId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var found = await WalkAllAsync<Appointment>(async (token, offset, c) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = SiteClock.StartOfDay(zone, day.AddDays(-1)),
                RequestEndDate = SiteClock.StartOfDay(zone, day.AddDays(1)),
                RequestLimit = PageSize,
                RequestOffset = offset
            }, cancellationToken: c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        return found.FirstOrDefault(a => a.Id == appointmentId);
    }

    public async Task<StudioBookingResponse> CancelAppointmentBookingAsync(Guid correlationId, string userName, string bookingId, CancellationToken ct)
    {
        var key = KeyOf(userName);
        var zone = await ZoneAsync(ct);
        var deadline = DateTime.UtcNow + WaitForOtherCaller;
        StudioAppointmentBooking row;
        while (true)
        {
            row = await _db.StudioAppointmentBookings.FirstOrDefaultAsync(b => b.BookingId == bookingId && b.IdentityKey == key, ct)
                  ?? throw StudioException.NotFound("There is no such booking.");

            if (row.State == StudioAppointmentBooking.Cancelled)
                return AppointmentResponse(correlationId, zone, row, "cancelled");
            if (row.State == StudioAppointmentBooking.Claiming && DateTime.UtcNow - row.ClaimedAtUtc <= StaleClaim)
                throw StudioException.Conflict("This booking is still being confirmed. Please try again in a moment.");
            if (row.State == StudioAppointmentBooking.Cancelling && DateTime.UtcNow - row.ClaimedAtUtc <= StaleClaim)
            {
                if (DateTime.UtcNow >= deadline)
                    throw StudioException.Conflict("This booking is being cancelled. Please try again in a moment.");
                await Task.Delay(300, ct);
                _db.ChangeTracker.Clear();
                continue;
            }

            row.State = StudioAppointmentBooking.Cancelling;
            row.ClaimedAtUtc = DateTime.UtcNow;
            row.Version++;
            if (await TrySaveAsync(ct)) break;
        }

        var start = new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc));
        try
        {
            var live = row.MindbodyAppointmentId is { } id
                ? await FindAppointmentByIdAsync(row.MindbodyClientId, id, start, zone, ct)
                : await FindAppointmentAsync(row.MindbodyClientId, row.SessionTypeId, start, zone, ct);

            if (live is null || !IsLive(live))
            {
                // Already gone from the studio: nothing left to cancel.
                await SetAppointmentStateAsync(row, StudioAppointmentBooking.Cancelled, ct);
                return AppointmentResponse(correlationId, zone, row, "cancelled");
            }

            if (start <= DateTimeOffset.UtcNow)
                throw StudioException.Conflict("This session has already started and can no longer be cancelled.");

            await _gateway.WriteAsync((token, c) => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = live.Id!.Value, Execute = "cancel" }
            }, cancellationToken: c), ct);
        }
        catch (StudioException ex)
        {
            if (ex.StatusCode is 400 or 404 or 409)
            {
                Appointment? now = null;
                try
                {
                    now = row.MindbodyAppointmentId is { } id
                        ? await FindAppointmentByIdAsync(row.MindbodyClientId, id, start, zone, ct)
                        : await FindAppointmentAsync(row.MindbodyClientId, row.SessionTypeId, start, zone, ct);
                    if (now is null || !IsLive(now))
                    {
                        await SetAppointmentStateAsync(row, StudioAppointmentBooking.Cancelled, ct);
                        return AppointmentResponse(correlationId, zone, row, "cancelled");
                    }
                }
                catch (StudioException) { /* cannot tell: keep the refusal */ }
            }
            await SetAppointmentStateAsync(row, StudioAppointmentBooking.Booked, ct);
            throw;
        }
        catch (OutcomeUnknownException ex)
        {
            var now = row.MindbodyAppointmentId is { } id
                ? await FindAppointmentByIdAsync(row.MindbodyClientId, id, start, zone, ct)
                : await FindAppointmentAsync(row.MindbodyClientId, row.SessionTypeId, start, zone, ct);
            if (now is not null && IsLive(now))
            {
                _logger.LogError(ex, "Cancelling appointment booking {BookingId} has an unknown outcome", bookingId);
                throw new StudioException(504, "The studio did not confirm the cancellation yet. Please try again.", ex);
            }
        }

        await SetAppointmentStateAsync(row, StudioAppointmentBooking.Cancelled, ct);
        return AppointmentResponse(correlationId, zone, row, "cancelled");
    }

    // ================================================================ front desk

    public async Task<StudioBookingResponse> BookClassForShopperAsync(Guid correlationId, AdminClassBookingRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper))
            throw StudioException.BadRequest("shopper is required.");
        var user = await _users.FindByNameAsync(request.Shopper.Trim());
        if (user?.UserName is null)
            throw StudioException.NotFound("There is no such shopper.");
        return await BookClassAsync(correlationId, user.UserName, request.ClassId, request, staff: true, ct);
    }
}
