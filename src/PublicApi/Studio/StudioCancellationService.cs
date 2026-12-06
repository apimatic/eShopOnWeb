using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Cancels a shopper's own booking; a repeated cancel of the same booking succeeds again.</summary>
public class StudioCancellationService
{
    private readonly CatalogContext _db;
    private readonly StudioGateway _gw;
    private readonly StudioCatalog _catalog;
    private readonly StudioClientService _clients;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioCancellationService> _logger;

    public StudioCancellationService(CatalogContext db, StudioGateway gw, StudioCatalog catalog, StudioClientService clients,
        SiteClock clock, ILogger<StudioCancellationService> logger)
    {
        _db = db;
        _gw = gw;
        _catalog = catalog;
        _clients = clients;
        _clock = clock;
        _logger = logger;
    }

    public Task CancelClassAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, bookingId, "class", ct);

    public Task CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct)
        => CancelAsync(userName, bookingId, "appt", ct);

    private async Task CancelAsync(string userName, long bookingId, string kind, CancellationToken ct)
    {
        var cancelKey = $"{kind}|{bookingId}";

        // Ownership: only a booking this app recorded for the caller (or its finished cancellation) is theirs.
        var done = await _db.StudioCancellations.AsNoTracking()
            .FirstOrDefaultAsync(c => c.BookingKey == cancelKey && c.UserName == userName && c.Status == StudioClaimStatus.Done, ct);
        if (done != null) return;

        var booking = await _db.StudioBookings
            .FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.MindbodyBookingId == bookingId
                                      && b.Status == StudioClaimStatus.Done, ct);
        if (booking == null)
            throw new StudioException(HttpStatusCode.NotFound, "There is no such booking.");
        if (booking.StartUtc <= _clock.UtcNow.UtcDateTime)
            throw new StudioException(HttpStatusCode.Conflict, "That booking has already started and cannot be cancelled.");

        var clientId = await _clients.RequireExistingAsync(userName, ct);
        var zone = await _clock.ZoneAsync(ct);

        var claim = new StudioCancellation
        {
            BookingKey = cancelKey,
            UserName = userName,
            Status = StudioClaimStatus.Pending,
            CreatedUtc = _clock.UtcNow.UtcDateTime,
        };
        _db.StudioCancellations.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var row = await _db.StudioCancellations.AsNoTracking().FirstAsync(c => c.BookingKey == cancelKey, ct);
            if (row.UserName != userName) throw new StudioException(HttpStatusCode.NotFound, "There is no such booking.");
            if (row.Status == StudioClaimStatus.Done) return;
            if (!await StillBookedAsync(clientId, booking, kind, zone, ct))
            {
                await FinishAsync(cancelKey, booking, ct);
                return;
            }
            if (_clock.UtcNow.UtcDateTime - row.CreatedUtc <= StudioClientService.StaleClaim)
                throw new StudioException(HttpStatusCode.Conflict, "That cancellation is being processed; please try again in a moment.");
            // stale and the booking is still there: the earlier attempt never reached the studio, go again
        }

        // Booking absent from the client's own schedule: already cancelled on the studio side.
        if (!await StillBookedAsync(clientId, booking, kind, zone, ct))
        {
            await FinishAsync(cancelKey, booking, ct);
            return;
        }

        try
        {
            if (kind == "class")
            {
                await _gw.StaffAsync((tok, o, c) => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClassId = booking.TargetId,
                        ClientId = clientId,
                        VisitId = (int)bookingId,
                        SendEmail = false,
                    },
                }, o, c), ct, write: true);
            }
            else
            {
                await _gw.StaffAsync((tok, o, c) => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = tok,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, o, c), ct, write: true);
            }
            await FinishAsync(cancelKey, booking, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            if (!await StillBookedAsync(clientId, booking, kind, zone, ct))
            {
                _logger.LogWarning("Cancellation settled by re-reading the schedule");
                await FinishAsync(cancelKey, booking, ct);
                return;
            }
            _logger.LogError("Cancellation outcome unknown; claim left pending");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not confirm the cancellation; please try again.", ex);
        }
        catch (StudioException)
        {
            var pending = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.BookingKey == cancelKey && c.Status == StudioClaimStatus.Pending, ct);
            if (pending != null)
            {
                _db.StudioCancellations.Remove(pending);
                await _db.SaveChangesAsync(ct);
            }
            throw;
        }
    }

    private async Task<bool> StillBookedAsync(string clientId, StudioBooking booking, string kind, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = new DateTimeOffset(DateTime.SpecifyKind(booking.StartUtc, DateTimeKind.Utc));
        var visits = await _catalog.ClientScheduleAsync(clientId, start, ct);
        if (kind == "class")
            return visits.Any(v => v.Id == booking.MindbodyBookingId && v.LateCancelled != true);
        return visits.Any(v => v.AppointmentId == booking.MindbodyBookingId
                               && v.AppointmentStatus != AppointmentStatus.Cancelled
                               && v.AppointmentStatus != AppointmentStatus.LateCancelled);
    }

    private async Task FinishAsync(string cancelKey, StudioBooking booking, CancellationToken ct)
    {
        var row = await _db.StudioCancellations.FirstAsync(c => c.BookingKey == cancelKey, ct);
        row.Status = StudioClaimStatus.Done;
        _db.StudioBookings.Remove(booking); // frees the class/time for a later re-booking
        await _db.SaveChangesAsync(ct);
    }
}
