using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using AppointmentReqs = MindbodyPublicApi.Requests.AppointmentApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Write-side features: book and cancel classes and appointments. Every write is
/// claim (a row whose primary key the store refuses a second time) -> Mindbody call -> record the result, so a
/// request the mobile app sends again after a timeout is answered with the first one's result.
/// </summary>
public sealed class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioCatalogService _catalog;
    private readonly StudioClientService _clients;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway gw, StudioCatalogService catalog, StudioClientService clients,
        SiteClock clock, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gw = gw;
        _catalog = catalog;
        _clients = clients;
        _clock = clock;
        _logger = logger;
    }

    // ---- claims -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Claims a booking. Returns the open row for the target when one exists (Pending or Booked); otherwise inserts
    /// the next generation. Two requests inserting the same key: the store refuses one (DbUpdateException).
    /// </summary>
    private async Task<(StudioBooking Row, bool Existing)> ClaimAsync(string buyer, string kind, string target, string clientId,
        DateTime start, DateTime end, int? classId, string? claimId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var latest = await _db.StudioBookings
                .Where(b => b.BuyerId == buyer && b.Kind == kind && b.TargetKey == target)
                .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
            if (latest is not null && latest.State != StudioBookingState.Cancelled) return (latest, true);

            var row = new StudioBooking
            {
                BuyerId = buyer, Kind = kind, TargetKey = target, Generation = (latest?.Generation ?? 0) + 1,
                State = StudioBookingState.Pending, MindbodyClientId = clientId, ClassId = classId, ClaimId = claimId,
                StartLocal = start, EndLocal = end,
            };
            _db.StudioBookings.Add(row);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (row, false);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                _db.Entry(row).State = EntityState.Detached;   // lost the race: read the winner's row
            }
        }
        throw StudioException.Conflict("The booking is being made by another request, try again.");
    }

    private async Task<StudioBooking?> FindBookedAsync(string buyer, string kind, string target, CancellationToken ct)
        => await _db.StudioBookings
            .Where(b => b.BuyerId == buyer && b.Kind == kind && b.TargetKey == target && b.State == StudioBookingState.Booked && b.ProviderBookingId != null)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);

    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);

    private static bool IsStale(StudioBooking row) => DateTime.UtcNow - row.CreatedUtc > ClaimTtl;

    private async Task CompleteAsync(StudioBooking row, long? providerId, CancellationToken ct)
    {
        row.ProviderBookingId = providerId;
        row.State = StudioBookingState.Booked;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Waits a few seconds for the request holding the claim to finish; null when it has not.</summary>
    private async Task<StudioBooking?> WaitForBookedAsync(StudioBooking row, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            await _db.Entry(row).ReloadAsync(ct);
            if (row.State == StudioBookingState.Booked && row.ProviderBookingId is not null) return row;
            if (row.State == StudioBookingState.Cancelled) return null;
            await Task.Delay(300, ct);
        }
        return null;
    }

    private async Task ReleaseAsync(StudioBooking row)
    {
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ---- class bookings -----------------------------------------------------------------------------------------

    public async Task<StudioBookingDto> BookClassAsync(string buyer, int classId, StudioRegistration? registration, bool shopperView, CancellationToken ct)
    {
        // The same request again (the app resends after a timeout): answer with the booking already made.
        var made = await FindBookedAsync(buyer, StudioBookingKind.Class, classId.ToString(CultureInfo.InvariantCulture), ct);
        if (made is not null) return ClassResult(made, await _clock.GetZoneAsync(ct));

        var clientId = await _clients.EnsureClientAsync(buyer, registration, ct);
        var cls = await _catalog.FindClassAsync(classId, shopperView, clientId, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var start = SiteClock.Wall(cls.StartDateTime!.Value);
        var end = SiteClock.Wall(cls.EndDateTime!.Value);

        var (row, existing) = await ClaimAsync(buyer, StudioBookingKind.Class, classId.ToString(CultureInfo.InvariantCulture), clientId, start, end, classId, null, ct);
        if (existing && row.State == StudioBookingState.Booked && row.ProviderBookingId is not null)
            return ClassResult(row, zone);   // the same request again: same answer
        if (existing)
        {
            // Another request holds the claim and has not finished. Wait for it instead of sending a second write.
            if (await WaitForBookedAsync(row, ct) is { } booked) return ClassResult(booked, zone);
            var visit = await FindClassVisitAsync(row.MindbodyClientId, classId, start, ct);   // settle by reading, not writing
            if (visit?.Id is not null) { await CompleteAsync(row, visit.Id, ct); return ClassResult(row, zone); }
            if (!IsStale(row)) throw StudioException.Conflict("The booking is being made by another request, send it again shortly.");
        }

        long? visitId = null;
        var relinked = false;
        for (var attempt = 0; visitId is null; attempt++)
        {
            try
            {
                visitId = await AddToClassAsync(row.MindbodyClientId, classId, ct);
            }
            catch (MindbodyRefusal r) when (r.Code == "ClientNotFound" && !relinked)
            {
                // The stored client is gone from Mindbody: find or make it again, then send the booking once more.
                relinked = true;
                row.MindbodyClientId = await _clients.RelinkAsync(buyer, registration, ct);
                await _db.SaveChangesAsync(ct);
            }
            catch (MindbodyRefusal r)
            {
                // Already booked? Mindbody's refusal may mean this client is already in the class: re-read.
                var visit = await FindClassVisitAsync(row.MindbodyClientId, classId, start, ct);
                if (visit?.Id is not null) { visitId = visit.Id; break; }
                await ReleaseAsync(row);
                throw r.ToStudioException();
            }
            catch (MindbodyUnknownException ex)
            {
                // The booking may have landed: settle by re-reading the client's schedule, then resend once.
                var visit = await FindClassVisitAsync(row.MindbodyClientId, classId, start, ct);
                if (visit?.Id is not null) { visitId = visit.Id; break; }
                if (attempt >= 1) throw new StudioException(504, "The studio system did not confirm the booking; send the request again.", ex);
            }
        }

        row.ProviderBookingId = visitId;
        row.State = StudioBookingState.Booked;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Class {ClassId} booked (visit {VisitId})", classId, visitId);
        return ClassResult(row, zone);
    }

    private async Task<long?> AddToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await _gw.CallAsync(token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, cancellationToken: ct), ct);
        return r.Visit?.Id ?? throw new StudioException(502, "The studio did not return the booking.");
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTime classStart, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = classStart.Date;
        var (items, truncated, _) = await StudioCatalogService.PageAsync(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = SiteClock.ForMindbody(day, zone), RequestEndDate = SiteClock.ForMindbody(day.AddDays(1).AddSeconds(-1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits, r.PaginationResponse);
        }, ct);
        var visit = items.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
        if (visit is null && truncated) throw new StudioException(504, "The studio schedule could not be read completely, try again.");
        return visit;
    }

    private static StudioBookingDto ClassResult(StudioBooking row, TimeZoneInfo zone) => new(
        StudioBookingKind.Class, row.ProviderBookingId!.Value, row.ClassId, null, null,
        SiteClock.Iso(row.StartLocal, zone), SiteClock.Iso(row.EndLocal, zone), "booked");

    // ---- appointment bookings -----------------------------------------------------------------------------------

    public async Task<StudioBookingDto> BookAppointmentAsync(string buyer, int sessionTypeId, int locationId, DateTimeOffset startInstant,
        StudioRegistration? registration, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var start = await _clock.ToSiteWallAsync(startInstant, ct);
        var madeTarget = $"{sessionTypeId}:{locationId}:{start:yyyyMMddHHmm}";
        var made = await FindBookedAsync(buyer, StudioBookingKind.Appointment, madeTarget, ct);
        if (made is not null) return AppointmentResult(made, sessionTypeId, locationId, zone);
        if (start <= await _clock.NowLocalAsync(ct)) throw StudioException.BadRequest("startTime is in the past.");

        // What this application offers: an online session type of the studio, at a studio location, on its start grid.
        var st = await _catalog.FindSessionTypeAsync(sessionTypeId, ct);
        await _catalog.FindLocationAsync(locationId, ct);
        var length = st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value : throw StudioException.Conflict($"Session type {sessionTypeId} has no standard length.");
        var grid = await _catalog.ListSlotsAsync(sessionTypeId, DateOnly.FromDateTime(start), DateOnly.FromDateTime(start), ct);
        var wantedStart = SiteClock.Iso(start, zone);
        if (grid.Slots.All(s => s.StartTime != wantedStart))
            throw StudioException.BadRequest("startTime is not a start time of this session type.");

        var staffId = await PickTrainerAsync(sessionTypeId, locationId, start, ct);
        var end = start.AddMinutes(length);

        var clientId = await _clients.EnsureClientAsync(buyer, registration, ct);
        var target = $"{sessionTypeId}:{locationId}:{start:yyyyMMddHHmm}";
        var claimId = Guid.NewGuid().ToString("N");
        var (row, existing) = await ClaimAsync(buyer, StudioBookingKind.Appointment, target, clientId, start, end, null, claimId, ct);
        if (existing && row.State == StudioBookingState.Booked && row.ProviderBookingId is not null)
            return AppointmentResult(row, sessionTypeId, locationId, zone);
        claimId = row.ClaimId ?? claimId;
        if (existing)
        {
            if (await WaitForBookedAsync(row, ct) is { } booked) return AppointmentResult(booked, sessionTypeId, locationId, zone);
            var mine = await FindAppointmentAsync(row.MindbodyClientId, sessionTypeId, start, claimId, ct);
            if (mine?.Id is not null) { await CompleteAsync(row, mine.Id, ct); return AppointmentResult(row, sessionTypeId, locationId, zone); }
            if (!IsStale(row)) throw StudioException.Conflict("The booking is being made by another request, send it again shortly.");
        }

        long? appointmentId = null;
        var relinked = false;
        for (var attempt = 0; appointmentId is null; attempt++)
        {
            try
            {
                var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.AddAppointment(new AppointmentReqs.AddAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId, Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = row.MindbodyClientId, LocationId = locationId, SessionTypeId = sessionTypeId, StaffId = staffId,
                        StartDateTime = SiteClock.ForMindbody(start, zone), StaffRequested = false, SendEmail = false, PartnerExternalId = claimId,
                    },
                }, cancellationToken: ct), ct);
                appointmentId = r.Appointment?.Id ?? throw new StudioException(502, "The studio did not return the appointment.");
            }
            catch (MindbodyRefusal r) when (r.Code == "ClientNotFound" && !relinked)
            {
                relinked = true;
                row.MindbodyClientId = await _clients.RelinkAsync(buyer, registration, ct);
                await _db.SaveChangesAsync(ct);
            }
            catch (MindbodyRefusal r)
            {
                // The slot may already hold THIS client's appointment (an earlier send of the same request).
                var mine = await FindAppointmentAsync(row.MindbodyClientId, sessionTypeId, start, claimId, ct);
                if (mine?.Id is not null) { appointmentId = mine.Id; break; }
                await ReleaseAsync(row);
                throw r.ToStudioException();
            }
            catch (MindbodyUnknownException ex)
            {
                var mine = await FindAppointmentAsync(row.MindbodyClientId, sessionTypeId, start, claimId, ct);
                if (mine?.Id is not null) { appointmentId = mine.Id; break; }
                if (attempt >= 1) throw new StudioException(504, "The studio system did not confirm the booking; send the request again.", ex);
            }
        }

        row.ProviderBookingId = appointmentId;
        row.State = StudioBookingState.Booked;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Appointment {AppointmentId} booked", appointmentId);
        return AppointmentResult(row, sessionTypeId, locationId, zone);
    }

    /// <summary>The trainer to book: of the availabilities covering the start at that location, the lowest staff id.</summary>
    private async Task<long> PickTrainerAsync(int sessionTypeId, int locationId, DateTime start, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = start.Date;
        var (items, truncated, _) = await StudioCatalogService.PageAsync(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new AppointmentReqs.GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = SiteClock.ForMindbody(day, zone), RequestEndDate = SiteClock.ForMindbody(day, zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse);
        }, ct);
        // availabilities carry the site's wall-clock times
        var free = items.Where(a => a.Staff?.Id is not null && a.StartDateTime is not null
                && SiteClock.Wall(a.StartDateTime.Value) <= start
                && (a.BookableEndDateTime is null || start <= SiteClock.Wall(a.BookableEndDateTime.Value)))
            .Select(a => a.Staff!.Id!.Value).ToList();
        if (free.Count > 0) return free.Min();
        if (truncated) throw new StudioException(409, "The trainers' availability could not be confirmed, try again.");
        throw StudioException.Conflict("No trainer is free at that time.");
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, int? sessionTypeId, DateTime startWall, string? claimId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = startWall.Date;
        var (items, truncated, _) = await StudioCatalogService.PageAsync(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new AppointmentReqs.GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = SiteClock.ForMindbody(day.AddDays(-1), zone), RequestEndDate = SiteClock.ForMindbody(day.AddDays(1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse);
        }, ct);
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(startWall, DateTimeKind.Unspecified), zone);
        var found = items.FirstOrDefault(a => !IsCancelled(a.Status?.ToString()) &&
            ((claimId is not null && a.PartnerExternalId == claimId) ||
             (a.SessionTypeId == sessionTypeId && a.StartDateTime is not null && AppointmentInstantUtc(a.StartDateTime.Value) == startUtc)));
        if (found is null && truncated) throw new StudioException(504, "The studio appointments could not be read completely, try again.");
        return found;
    }

    /// <summary>GetStaffAppointments sends zone-less UTC times (verified against the sandbox).</summary>
    private static DateTime AppointmentInstantUtc(DateTimeOffset v) => DateTime.SpecifyKind(v.DateTime, DateTimeKind.Utc);

    private static bool IsCancelled(string? status) => status is "Cancelled" or "LateCancelled";

    private static StudioBookingDto AppointmentResult(StudioBooking row, int sessionTypeId, int locationId, TimeZoneInfo zone) => new(
        StudioBookingKind.Appointment, row.ProviderBookingId!.Value, null, sessionTypeId, locationId,
        SiteClock.Iso(row.StartLocal, zone), SiteClock.Iso(row.EndLocal, zone), "booked");

    // ---- cancel -------------------------------------------------------------------------------------------------

    private async Task<StudioBooking> FindOwnBookingAsync(string buyer, string kind, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings
            .Where(b => b.BuyerId == buyer && b.Kind == kind && b.ProviderBookingId == bookingId)
            .OrderByDescending(b => b.Generation).FirstOrDefaultAsync(ct);
        return row ?? throw StudioException.NotFound($"Booking {bookingId} was not found for this user.");
    }

    public async Task<StudioCancelDto> CancelClassBookingAsync(string buyer, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnBookingAsync(buyer, StudioBookingKind.Class, bookingId, ct);
        if (row.State == StudioBookingState.Cancelled) return new(StudioBookingKind.Class, bookingId, "cancelled");   // done already

        try
        {
            await _gw.CallAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                Body = new RemoveClientFromClassRequest { ClassId = row.ClassId!.Value, ClientId = row.MindbodyClientId, SendEmail = false },
            }, cancellationToken: ct), ct);
        }
        catch (Exception ex) when (ex is MindbodyRefusal or MindbodyUnknownException)
        {
            // Refused (e.g. "No class visit found") or no answer: read the schedule. No live visit means it is cancelled.
            var visit = await FindClassVisitAsync(row.MindbodyClientId, row.ClassId!.Value, row.StartLocal, ct);
            if (visit is not null)
            {
                if (ex is MindbodyRefusal r) throw r.ToStudioException();
                throw new StudioException(504, "The studio system did not confirm the cancellation; send the request again.", ex);
            }
        }

        row.State = StudioBookingState.Cancelled;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Class booking {BookingId} cancelled", bookingId);
        return new(StudioBookingKind.Class, bookingId, "cancelled");
    }

    public async Task<StudioCancelDto> CancelAppointmentBookingAsync(string buyer, long bookingId, CancellationToken ct)
    {
        var row = await FindOwnBookingAsync(buyer, StudioBookingKind.Appointment, bookingId, ct);
        if (row.State == StudioBookingState.Cancelled) return new(StudioBookingKind.Appointment, bookingId, "cancelled");

        try
        {
            await _gw.CallAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new AppointmentReqs.UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
            }, cancellationToken: ct), ct);
        }
        catch (Exception ex) when (ex is MindbodyRefusal or MindbodyUnknownException)
        {
            // Refused ("Appointment Id ... not found") or no answer: no live appointment with that id means it is cancelled.
            var live = await FindAppointmentByIdAsync(row, bookingId, ct);
            if (live is not null)
            {
                if (ex is MindbodyRefusal r) throw r.ToStudioException();
                throw new StudioException(504, "The studio system did not confirm the cancellation; send the request again.", ex);
            }
        }

        row.State = StudioBookingState.Cancelled;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Appointment booking {BookingId} cancelled", bookingId);
        return new(StudioBookingKind.Appointment, bookingId, "cancelled");
    }

    private async Task<Appointment?> FindAppointmentByIdAsync(StudioBooking row, long appointmentId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var day = row.StartLocal.Date;
        var (items, truncated, _) = await StudioCatalogService.PageAsync(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new AppointmentReqs.GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestClientId = row.MindbodyClientId,
                RequestStartDate = SiteClock.ForMindbody(day.AddDays(-1), zone), RequestEndDate = SiteClock.ForMindbody(day.AddDays(1), zone),
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse);
        }, ct);
        var live = items.FirstOrDefault(a => a.Id == appointmentId && !IsCancelled(a.Status?.ToString()));
        if (live is null && truncated) throw new StudioException(504, "The studio appointments could not be read completely, try again.");
        return live;
    }
}
