using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books classes and appointments. Every booking is claim -> Mindbody call -> record: the claim row's primary
/// key stops a repeated request (the mobile app resends) from reaching Mindbody twice.
/// </summary>
public class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly StudioGateway _gw;
    private readonly StudioCatalog _catalog;
    private readonly StudioClientService _clients;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, StudioGateway gw, StudioCatalog catalog, StudioClientService clients,
        SiteClock clock, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gw = gw;
        _catalog = catalog;
        _clients = clients;
        _clock = clock;
        _logger = logger;
    }

    // ------------------------------------------------------------------ classes

    /// <param name="newClient">Details for a first booking; null when booking for a shopper who already has a profile.</param>
    public async Task<StudioBookingResponse> BookClassAsync(string userName, StudioNewClientDetails? newClient, int classId,
        bool forShopperByStaff, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var key = $"{userName}|class|{classId}";

        var existing = await FindAsync(key, ct);
        if (existing is { Status: StudioClaimStatus.Done }) return Render(existing, zone);

        var clientId = forShopperByStaff
            ? await _clients.RequireExistingAsync(userName, ct)
            : await _clients.EnsureAsync(userName, newClient, ct);
        var cls = await _catalog.RequireAttendableClassAsync(classId, forShopperByStaff, ct);

        var claim = new StudioBooking
        {
            ClaimKey = key,
            Kind = "class",
            UserName = userName,
            TargetId = classId,
            StartUtc = StudioCatalog.Start(cls, zone).UtcDateTime,
            EndUtc = StudioCatalog.End(cls, zone).UtcDateTime,
            Status = StudioClaimStatus.Pending,
            CreatedUtc = _clock.UtcNow.UtcDateTime,
        };
        if (!await TryClaimAsync(claim, ct))
            return await SettleExistingAsync(key, clientId, zone, ct);

        return await WriteAsync(claim, clientId, zone, async () =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId,
                    SendEmail = false,
                    BookAsDropIn = true,
                },
            }, o, c), ct, write: true);
            return r.Visit?.Id;
        }, () => FindClassVisitAsync(clientId, claim, ct), ct);
    }

    private async Task<long?> FindClassVisitAsync(string clientId, StudioBooking claim, CancellationToken ct)
    {
        var visits = await _catalog.ClientScheduleAsync(clientId, new DateTimeOffset(claim.StartUtc, TimeSpan.Zero), ct);
        return visits.FirstOrDefault(v => v.ClassId == claim.TargetId && v.Id != null)?.Id;
    }

    // -------------------------------------------------------------- appointments

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, StudioNewClientDetails? newClient,
        int sessionTypeId, int locationId, DateTimeOffset startTime, long? staffId, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var key = $"{userName}|appt|{sessionTypeId}|{locationId}|{startTime.UtcDateTime:yyyyMMddTHHmmssZ}";

        var existing = await FindAsync(key, ct);
        if (existing is { Status: StudioClaimStatus.Done }) return Render(existing, zone);

        var type = await _catalog.RequireSessionTypeAsync(sessionTypeId, ct);
        await _catalog.RequireLocationAsync(locationId, ct);
        var clientId = await _clients.EnsureAsync(userName, newClient, ct);
        var slot = await _catalog.ValidateAppointmentAsync(type, locationId, startTime, staffId, ct);

        var claim = new StudioBooking
        {
            ClaimKey = key,
            Kind = "appt",
            UserName = userName,
            TargetId = sessionTypeId,
            StartUtc = slot.Start.UtcDateTime,
            EndUtc = slot.End.UtcDateTime,
            Status = StudioClaimStatus.Pending,
            CreatedUtc = _clock.UtcNow.UtcDateTime,
        };
        if (!await TryClaimAsync(claim, ct))
            return await SettleExistingAsync(key, clientId, zone, ct);

        return await WriteAsync(claim, clientId, zone, async () =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    // Verified against the sandbox: AddAppointment reads the wall-clock part of a zone-offset value as site time
                    // ("10:00:00+00:00" books 10:00 site time), whereas any real offset shifts it.
                    StartDateTime = new DateTimeOffset(slot.Start.DateTime, TimeSpan.Zero),
                    StaffId = slot.StaffId,
                    StaffRequested = slot.StaffRequested,
                    ResourceIds = slot.ResourceIds,
                    SendEmail = false,
                },
            }, o, c), ct, write: true);
            return r.Appointment?.Id;
        }, () => FindAppointmentAsync(clientId, claim, slot.StaffId, zone, ct), ct);
    }

    private async Task<long?> FindAppointmentAsync(string clientId, StudioBooking claim, long staffId, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = new DateTimeOffset(claim.StartUtc, TimeSpan.Zero);
        var visits = await _catalog.ClientScheduleAsync(clientId, start, ct);
        var wall = SiteClock.InSite(start, zone).DateTime;
        var hit = visits.FirstOrDefault(v => v.AppointmentId != null
            && v.AppointmentStatus != MindbodyPublicApi.Models.Enums.AppointmentStatus.Cancelled
            && v.AppointmentStatus != MindbodyPublicApi.Models.Enums.AppointmentStatus.LateCancelled
            && v.StartDateTime != null
            && (v.StartDateTime.Value.UtcDateTime == start.UtcDateTime || v.StartDateTime.Value.DateTime == wall));
        return hit?.AppointmentId;
    }

    // ------------------------------------------------------------------ shared

    private async Task<StudioBooking?> FindAsync(string key, CancellationToken ct)
        => await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == key, ct);

    private async Task<bool> TryClaimAsync(StudioBooking claim, CancellationToken ct)
    {
        _db.StudioBookings.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<StudioBookingResponse> WriteAsync(StudioBooking claim, string clientId, TimeZoneInfo zone,
        Func<Task<long?>> write, Func<Task<long?>> reRead, CancellationToken ct)
    {
        try
        {
            var id = await write();
            if (id == null)
                throw new StudioException(HttpStatusCode.BadGateway, "The studio did not return a booking id.", outcomeUnknown: true);
            return Render(await CompleteAsync(claim.ClaimKey, id.Value, ct), zone);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The booking may exist: settle it from the client's schedule before answering.
            var id = await reRead();
            if (id != null)
            {
                _logger.LogWarning("Booking {Kind} settled by re-reading the schedule", claim.Kind);
                return Render(await CompleteAsync(claim.ClaimKey, id.Value, ct), zone);
            }
            _logger.LogError("Booking {Kind} outcome unknown; claim left pending", claim.Kind);
            throw new StudioException(HttpStatusCode.ServiceUnavailable,
                "The studio did not confirm the booking; please try again.", ex);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim.ClaimKey, ct);
            throw;
        }
    }

    private async Task<StudioBooking> CompleteAsync(string key, long bookingId, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstAsync(b => b.ClaimKey == key, ct);
        row.MindbodyBookingId = bookingId;
        row.Status = StudioClaimStatus.Done;
        await _db.SaveChangesAsync(ct);
        return row;
    }

    private async Task ReleaseAsync(string key, CancellationToken ct)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == key && b.Status == StudioClaimStatus.Pending, ct);
        if (row == null) return;
        _db.StudioBookings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>A second request found the claim: replay a finished booking, or settle a pending one.</summary>
    private async Task<StudioBookingResponse> SettleExistingAsync(string key, string clientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var row = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.ClaimKey == key, ct);
        if (row.Status == StudioClaimStatus.Done) return Render(row, zone);

        long? id = row.Kind == "class"
            ? await FindClassVisitAsync(clientId, row, ct)
            : await FindAppointmentAsync(clientId, row, 0, zone, ct);
        if (id != null) return Render(await CompleteAsync(key, id.Value, ct), zone);

        if (_clock.UtcNow.UtcDateTime - row.CreatedUtc > StudioClientService.StaleClaim)
        {
            await ReleaseAsync(key, ct);
            throw new StudioException(HttpStatusCode.Conflict, "The earlier attempt did not complete; please send the booking again.");
        }
        throw new StudioException(HttpStatusCode.Conflict, "That booking is being processed; please try again in a moment.");
    }

    private static StudioBookingResponse Render(StudioBooking row, TimeZoneInfo zone) => new(
        row.MindbodyBookingId ?? 0, row.Kind == "class" ? "class" : "appointment", row.TargetId,
        SiteClock.Iso(new DateTimeOffset(DateTime.SpecifyKind(row.StartUtc, DateTimeKind.Utc)), zone),
        SiteClock.Iso(new DateTimeOffset(DateTime.SpecifyKind(row.EndUtc, DateTimeKind.Utc)), zone));
}
