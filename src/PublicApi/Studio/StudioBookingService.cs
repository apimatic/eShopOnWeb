using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books and cancels studio places. Every write follows one order: claim (a row whose primary key refuses a second
/// claimant) -> Mindbody call -> record the result. A repeat of the same request meets the claim instead of Mindbody.
/// </summary>
public class StudioBookingService
{
    private const string ClassKind = "class";
    private const string ApptKind = "appt";
    private const string Booked = StudioClaimStatus.Active;

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioSite _site;
    private readonly StudioScheduleService _schedule;
    private readonly StudioClientService _clients;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway gateway, StudioSite site,
        StudioScheduleService schedule, StudioClientService clients, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gw = gateway;
        _site = site;
        _schedule = schedule;
        _clients = clients;
        _logger = logger;
    }

    // ==== class bookings (features 3a and 6) ========================================================================

    public async Task<StudioBookingDto> BookClassAsync(string userName, int classId, NewClientDetails? details,
        bool asAdmin, CancellationToken ct)
    {
        // A repeat of a request that already succeeded (the mobile app resends when it hears nothing) gets the same
        // success, before anything else is checked: the class is no longer "open" to someone who holds a place in it.
        var already = await FindBookedAsync(StudioClientService.UserKey(userName), ClassKind, classId.ToString(), ct);
        if (already is not null)
            return already;

        var clientId = await _clients.ResolveAsync(userName, details, ct);

        // The class must exist in the timetable; a shopper is only offered what feature 1 lists.
        var (cls, start, end, zone) = await _schedule.FindClassAsync(classId, clientId, schedulingWindowOnly: !asAdmin, ct);
        if (cls is null)
            throw StudioException.NotFound("There is no such class in the studio's timetable.");
        var now = _site.UtcNow;
        if (cls.IsCanceled == true)
            throw StudioException.Conflict("That class has been cancelled.");
        if (start <= now)
            throw StudioException.Conflict("That class has already started.");
        if (StudioScheduleService.IsFull(cls))
            throw StudioException.Conflict("That class is full.");
        if (!asAdmin && !StudioScheduleService.IsOfferedToShoppers(cls, start, zone, now, forKnownClient: true))
            throw StudioException.Conflict("That class is not open for booking.");

        var key = StudioClientService.UserKey(userName);
        var reference = classId.ToString();
        var claim = new StudioBooking
        {
            UserKey = key, Kind = ClassKind, Reference = reference, Status = StudioClaimStatus.Pending,
            ClassId = classId, MindbodyClientId = clientId, StartUtc = start.ToUniversalTime(),
            EndUtc = end.ToUniversalTime(), CreatedUtc = now,
        };

        var (row, replay) = await ClaimBookingAsync(claim, ct);
        if (replay is not null)
            return replay;
        if (row.Status == Booked)   // a stale claim turned out to be done already
            return ToDto(row, zone);

        try
        {
            var response = await _gw.WriteAsync((token, options, c) => _gw.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
                }, options, c), ct);
            var visitId = response.Visit?.Id
                ?? throw new MindbodyUnknownOutcomeException("The studio booked without returning a booking id.",
                    new InvalidOperationException("No visit id"));
            return await RecordBookedAsync(row, visitId, zone, ct);
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            // The connection failed after Mindbody may have booked: look for the visit instead of reporting failure.
            _logger.LogWarning(ex, "Settling an unknown AddClientToClass outcome for class {ClassId}.", classId);
            var visit = await FindClassVisitAsync(clientId, classId, start, zone, ct);
            if (visit?.Id is { } id)
                return await RecordBookedAsync(row, id, zone, ct);
            await ReleaseBookingAsync(row, ct);
            throw StudioException.Unavailable("The studio did not confirm the booking; nothing was booked, please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(row, ct);
            throw;
        }
    }

    private async Task<StudioBookingDto?> FindBookedAsync(string key, string kind, string reference, CancellationToken ct)
    {
        var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(
            b => b.UserKey == key && b.Kind == kind && b.Reference == reference && b.Status == Booked, ct);
        return row is null ? null : ToDto(row, await _site.GetZoneAsync(ct));
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset start,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var visits = await ReadScheduleAsync(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
    }

    private async Task<List<VisitWithWaitlistInfo>> ReadScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var (items, truncated) = await _gw.ReadAllPagesAsync<VisitWithWaitlistInfo>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = StudioSite.DateParam(from, zone),
                RequestEndDate = StudioSite.DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.Visits, r.PaginationResponse);
        }, 10, ct);
        // An incomplete read never concludes "absent".
        if (truncated)
            throw StudioException.Unavailable("The studio's schedule could not be read completely; try again.");
        return items;
    }

    // ==== appointment bookings (feature 3b) =========================================================================

    public async Task<StudioBookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest request,
        CancellationToken ct)
    {
        if (request.SessionTypeId is not > 0)
            throw StudioException.BadRequest("sessionTypeId is required.");
        if (request.StartTime is null)
            throw StudioException.BadRequest("startTime is required (ISO-8601 with a UTC offset).");
        if (request.LocationId is not > 0)
            throw StudioException.BadRequest("locationId is required.");

        var zone = await _site.GetZoneAsync(ct);
        var start = StudioSite.ToSite(request.StartTime.Value, zone);
        var already = await FindBookedAsync(StudioClientService.UserKey(userName), ApptKind,
            $"{request.SessionTypeId}:{start.UtcTicks}", ct);
        if (already is not null)
            return already;

        var sessionType = await _schedule.RequireAppointmentTypeAsync(request.SessionTypeId.Value, ct);
        if (sessionType.ResourceRequired == true)
            throw StudioException.Unprocessable("That session needs a room or resource, which the app cannot choose yet.");

        var now = _site.UtcNow;
        if (start <= now)
            throw StudioException.Conflict("That time has already passed.");

        // The start must be one of the studio's session times and sit inside an availability with a free trainer.
        var startTimes = await _schedule.GetStartTimesAsync(sessionType.Id!.Value, ct);
        if (!startTimes.Contains(TimeOnly.FromDateTime(start.DateTime)))
            throw StudioException.BadRequest("That is not a time a session of this type can start.");
        var availability = await FindAvailabilityAsync(sessionType.Id.Value, request.LocationId.Value, request.StaffId, start,
            TimeSpan.FromMinutes(StudioScheduleService.LengthMinutes(sessionType)), zone, ct);
        if (availability is null)
            throw StudioException.Conflict("No trainer is free for that session at that time.");
        var staffId = availability.Staff?.Id;
        if (staffId is null)
            throw StudioException.Unavailable("The studio did not say which trainer is free.");

        var clientId = await _clients.ResolveAsync(userName, request, ct);

        var key = StudioClientService.UserKey(userName);
        var end = start.AddMinutes(StudioScheduleService.LengthMinutes(sessionType));
        var claim = new StudioBooking
        {
            UserKey = key, Kind = ApptKind, Reference = $"{sessionType.Id}:{start.UtcTicks}",
            Status = StudioClaimStatus.Pending, SessionTypeId = sessionType.Id, StaffId = staffId,
            LocationId = request.LocationId, MindbodyClientId = clientId, StartUtc = start.ToUniversalTime(),
            EndUtc = end.ToUniversalTime(), CreatedUtc = now,
        };
        var (row, replay) = await ClaimBookingAsync(claim, ct);
        if (replay is not null)
            return replay;
        if (row.Status == Booked)
            return ToDto(row, zone);

        try
        {
            var response = await _gw.WriteAsync((token, options, c) => _gw.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = request.LocationId.Value,
                        SessionTypeId = sessionType.Id,
                        StaffId = staffId,
                        StartDateTime = start,
                        SendEmail = false,
                    },
                }, options, c), ct);
            var id = response.Appointment?.Id
                ?? throw new MindbodyUnknownOutcomeException("The studio booked without returning a booking id.",
                    new InvalidOperationException("No appointment id"));
            return await RecordBookedAsync(row, id, zone, ct);
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogWarning(ex, "Settling an unknown AddAppointment outcome.");
            var found = await FindAppointmentAsync(clientId, sessionType.Id.Value, start, zone, ct);
            if (found?.Id is { } id)
                return await RecordBookedAsync(row, id, zone, ct);
            await ReleaseBookingAsync(row, ct);
            throw StudioException.Unavailable("The studio did not confirm the booking; nothing was booked, please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseBookingAsync(row, ct);
            throw;
        }
    }

    private async Task<Availability?> FindAvailabilityAsync(int sessionTypeId, int locationId, long? staffId,
        DateTimeOffset start, TimeSpan length, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = StudioSite.DateParam(DateOnly.FromDateTime(start.DateTime), zone);
        var (items, truncated) = await _gw.ReadAllPagesAsync<Availability>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestStartDate = day,
                RequestEndDate = day,
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.Availabilities, r.PaginationResponse);
        }, 5, ct);

        var match = items.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null &&
            (a.Location?.Id is null || a.Location.Id == locationId) &&
            StudioSite.FromProvider(a.StartDateTime.Value, zone) <= start &&
            // the last moment a session may START, and the whole session must fit inside the availability
            start <= StudioSite.FromProvider(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime.Value, zone) &&
            (a.EndDateTime is null || start + length <= StudioSite.FromProvider(a.EndDateTime.Value, zone)));
        if (match is null && truncated)
            throw StudioException.Unavailable("The studio's availability could not be read completely; try again.");
        return match;
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int sessionTypeId, DateTimeOffset start,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var appointments = await ReadAppointmentsAsync(clientId, null, day, day, ct);
        return appointments.FirstOrDefault(a =>
            a.SessionTypeId == sessionTypeId && a.StartDateTime is { } s &&
            StudioSite.FromProvider(s, zone).UtcTicks == start.UtcTicks && !IsCancelled(a));
    }

    private static bool IsCancelled(Appointment a) =>
        a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));

    private async Task<List<Appointment>> ReadAppointmentsAsync(string clientId, IReadOnlyList<int>? ids, DateOnly from,
        DateOnly to, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var (items, truncated) = await _gw.ReadAllPagesAsync<Appointment>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = StudioSite.DateParam(from, zone),
                RequestEndDate = StudioSite.DateParam(to, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.Appointments, r.PaginationResponse);
        }, 10, ct);
        if (truncated)
            throw StudioException.Unavailable("The studio's appointments could not be read completely; try again.");
        return items;
    }

    // ==== cancel (feature 4) =========================================================================================

    public Task<StudioCancellationDto> CancelClassAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, ClassKind, bookingId, ct);

    public Task<StudioCancellationDto> CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, ApptKind, bookingId, ct);

    private async Task<StudioCancellationDto> CancelAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var key = StudioClientService.UserKey(userName);
        var clientId = await _clients.FindAsync(userName, ct)
            ?? throw StudioException.NotFound("You have no such booking.");

        // Already cancelled by this caller (a repeat of the same request): the answer is the same success.
        var done = await _db.StudioCancellations.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
        if (done is not null && done.UserKey == key && done.Status == StudioClaimStatus.Active)
            return new StudioCancellationDto(bookingId, "cancelled");

        // Ownership: the booking this app made for the caller, or else a booking of the caller's own studio client.
        var row = await _db.StudioBookings.FirstOrDefaultAsync(
            b => b.UserKey == key && b.Kind == kind && b.BookingId == bookingId, ct);
        int? classId = row?.ClassId;
        if (row is null)
        {
            if (kind == ClassKind)
            {
                var today = _site.Today(await _site.GetZoneAsync(ct));
                var visits = await ReadScheduleAsync(clientId, today.AddDays(-30), today.AddDays(366), ct);
                var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClientId == clientId && v.ClassId is not null);
                classId = visit?.ClassId ?? throw StudioException.NotFound("You have no such booking.");
            }
            else
            {
                var today = _site.Today(await _site.GetZoneAsync(ct));
                var found = await ReadAppointmentsAsync(clientId, new[] { checked((int)bookingId) }, today.AddDays(-30),
                    today.AddDays(366), ct);
                if (!found.Any(a => a.Id == bookingId && !IsCancelled(a)))
                    throw StudioException.NotFound("You have no such booking.");
            }
        }

        // The claim: a second cancel of the same booking is refused by the primary key.
        var claim = new StudioCancellation
        {
            Kind = kind, BookingId = bookingId, UserKey = key, Status = StudioClaimStatus.Pending, CreatedUtc = _site.UtcNow,
        };
        _db.StudioCancellations.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.StudioCancellations.FirstOrDefaultAsync(x => x.Kind == kind && x.BookingId == bookingId, ct);
            if (existing is null || existing.UserKey != key)
                throw StudioException.NotFound("You have no such booking.");
            if (existing.Status == StudioClaimStatus.Active)
                return new StudioCancellationDto(bookingId, "cancelled");
            if (_site.UtcNow - existing.CreatedUtc < StudioClientService.PendingWindow)
                throw StudioException.Conflict("That booking is already being cancelled; try again in a moment.");
            existing.CreatedUtc = _site.UtcNow;   // a stale claim from an earlier attempt: take it over
            await _db.SaveChangesAsync(ct);
            claim = existing;
        }

        try
        {
            if (kind == ClassKind)
            {
                await _gw.WriteAsync((token, options, c) => _gw.Client.ClassApi.RemoveClientFromClass(
                    new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = classId!.Value,
                            ClientId = clientId,
                            VisitId = checked((int)bookingId),
                            SendEmail = false,
                        },
                    }, options, c), ct);
            }
            else
            {
                await _gw.WriteAsync((token, options, c) => _gw.Client.AppointmentApi.UpdateAppointment(
                    new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
                    }, options, c), ct);
            }
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogWarning(ex, "Settling an unknown cancel outcome for {Kind} booking {BookingId}.", kind, bookingId);
            var stillBooked = await IsStillBookedAsync(kind, clientId, classId, bookingId, ct);
            if (stillBooked)
            {
                await ReleaseCancellationAsync(claim, ct);
                throw StudioException.Unavailable("The studio did not confirm the cancellation; the booking is still in place, please try again.", ex);
            }
        }
        catch (StudioException)
        {
            await ReleaseCancellationAsync(claim, ct);
            throw;
        }

        claim.Status = StudioClaimStatus.Active;
        if (row is not null)
            _db.StudioBookings.Remove(row);   // the same place can be booked again later
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio {Kind} booking {BookingId} cancelled.", kind, bookingId);
        return new StudioCancellationDto(bookingId, "cancelled");
    }

    private async Task<bool> IsStillBookedAsync(string kind, string clientId, int? classId, long bookingId, CancellationToken ct)
    {
        var today = _site.Today(await _site.GetZoneAsync(ct));
        if (kind == ClassKind)
        {
            var visits = await ReadScheduleAsync(clientId, today.AddDays(-30), today.AddDays(366), ct);
            return visits.Any(v => v.Id == bookingId && v.LateCancelled != true);
        }
        var found = await ReadAppointmentsAsync(clientId, new[] { checked((int)bookingId) }, today.AddDays(-30), today.AddDays(366), ct);
        return found.Any(a => a.Id == bookingId && !IsCancelled(a));
    }

    // ==== claims =====================================================================================================

    /// <summary>
    /// Claims a booking by inserting its row. If the key is already claimed: a finished booking is returned as the
    /// answer (a repeated request gets the same success), a fresh claim means "in progress", and a stale one is taken over.
    /// </summary>
    private async Task<(StudioBooking Row, StudioBookingDto? Replay)> ClaimBookingAsync(StudioBooking claim, CancellationToken ct)
    {
        _db.StudioBookings.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (claim, null);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
        }

        var existing = await _db.StudioBookings.FirstAsync(
            b => b.UserKey == claim.UserKey && b.Kind == claim.Kind && b.Reference == claim.Reference, ct);
        var zone = await _site.GetZoneAsync(ct);
        if (existing.Status == Booked)
            return (existing, ToDto(existing, zone));
        if (_site.UtcNow - existing.CreatedUtc < StudioClientService.PendingWindow)
            throw StudioException.Conflict("That booking is already being made; try again in a moment.");

        // A stale pending claim: the earlier attempt may or may not have reached the studio. Look first.
        existing.CreatedUtc = _site.UtcNow;
        await _db.SaveChangesAsync(ct);
        if (existing.Kind == ClassKind && existing.ClassId is { } classId)
        {
            var visit = await FindClassVisitAsync(existing.MindbodyClientId, classId, existing.StartUtc, zone, ct);
            if (visit?.Id is { } id)
            {
                existing.BookingId = id;
                existing.Status = Booked;
                await _db.SaveChangesAsync(ct);
                return (existing, ToDto(existing, zone));
            }
        }
        else if (existing.SessionTypeId is { } sessionTypeId)
        {
            var appt = await FindAppointmentAsync(existing.MindbodyClientId, sessionTypeId, existing.StartUtc, zone, ct);
            if (appt?.Id is { } id)
            {
                existing.BookingId = id;
                existing.Status = Booked;
                await _db.SaveChangesAsync(ct);
                return (existing, ToDto(existing, zone));
            }
        }
        return (existing, null);
    }

    private async Task<StudioBookingDto> RecordBookedAsync(StudioBooking row, long bookingId, TimeZoneInfo zone, CancellationToken ct)
    {
        row.BookingId = bookingId;
        row.Status = Booked;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Studio {Kind} booking {BookingId} made for client {ClientId}.", row.Kind, bookingId, row.MindbodyClientId);
        return ToDto(row, zone);
    }

    private async Task ReleaseBookingAsync(StudioBooking row, CancellationToken ct)
    {
        if (row.Status != StudioClaimStatus.Pending)
            return;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseCancellationAsync(StudioCancellation claim, CancellationToken ct)
    {
        _db.StudioCancellations.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }

    private static StudioBookingDto ToDto(StudioBooking b, TimeZoneInfo zone) =>
        new(b.BookingId ?? 0, b.ClassId, b.SessionTypeId, StudioSite.ToSite(b.StartUtc, zone), StudioSite.ToSite(b.EndUtc, zone),
            b.LocationId, b.StaffId, "booked");
}
