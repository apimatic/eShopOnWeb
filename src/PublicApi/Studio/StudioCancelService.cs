using System;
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
using StatusEnum = MindbodyPublicApi.Models.Enums.Status;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioCancelDto(long BookingId, string Status);

/// <summary>
/// Feature 4: a shopper cancels their own booking. Ownership is proven first (our own booking record, an earlier
/// cancellation of theirs, or Mindbody's list of the caller's own client); anyone else's booking answers 404.
/// Repeating a cancel answers 200 again.
/// </summary>
public class StudioCancelService
{
    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioClock _clock;
    private readonly StudioClientService _clients;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioCancelService> _logger;

    public StudioCancelService(CatalogContext db, MindbodyGateway gateway, StudioClock clock,
        StudioClientService clients, TimeProvider time, ILogger<StudioCancelService> logger)
    {
        _db = db;
        _gateway = gateway;
        _clock = clock;
        _clients = clients;
        _time = time;
        _logger = logger;
    }

    private record Target(DateTimeOffset Start, int ClassId);

    // ------------------------------------------------------------------ class

    public async Task<StudioCancelDto> CancelClassAsync(string shopperKey, long bookingId, CancellationToken ct)
    {
        var clientId = await _clients.FindClientIdAsync(shopperKey, ct) ?? throw NotYours();
        var cancelKey = $"class:{bookingId}";
        var done = new StudioCancelDto(bookingId, "cancelled");

        var local = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.ShopperKey == shopperKey && b.Kind == StudioBookingKind.Class && b.MindbodyBookingId == bookingId, ct);

        Target target;
        if (local?.ClassId is { } cid)
            target = new Target(new DateTimeOffset(DateTime.SpecifyKind(local.StartUtc, DateTimeKind.Utc)), cid);
        else if (await CancelledBeforeAsync(cancelKey, shopperKey, ct))
            return done;
        else
        {
            var visit = await FindOwnVisitAsync(clientId, bookingId, ct) ?? throw NotYours();
            if (visit.ClassId is null || visit.StartDateTime is null) throw NotYours();
            target = new Target(visit.StartDateTime.Value, visit.ClassId.Value);
        }

        if (target.Start <= _clock.UtcNow)
            throw StudioException.Conflict("booking_started", "This booking has already started and can no longer be cancelled.");

        Task<bool> Gone(CancellationToken c) => VisitGoneAsync(clientId, bookingId, target, c);

        await RunCancelAsync(cancelKey, shopperKey, Gone, async c =>
        {
            await _gateway.CallAsync((token, cc) => _gateway.Client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClientId = clientId,
                        ClassId = target.ClassId,
                        VisitId = bookingId <= int.MaxValue ? (int)bookingId : null,
                    },
                }, cancellationToken: cc), c);
        }, ct);

        await DropBookingAsync(local);
        return done;
    }

    private async Task<Visit?> FindOwnVisitAsync(string clientId, long bookingId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var (visits, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = now.AddDays(-1),
                RequestEndDate = now.AddDays(400),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Visits,
            r => r.PaginationResponse,
            ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClientId == clientId && v.LateCancelled != true);
        if (visit == null && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be looked up right now.");
        return visit;
    }

    private async Task<bool> VisitGoneAsync(string clientId, long bookingId, Target target, CancellationToken ct)
    {
        var (visits, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = target.Start.AddDays(-1),
                RequestEndDate = target.Start.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Visits,
            r => r.PaginationResponse,
            ct);
        var present = visits.Any(v => v.Id == bookingId && v.LateCancelled != true);
        if (!present && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be checked right now.");
        return !present;
    }

    // ------------------------------------------------------------ appointment

    public async Task<StudioCancelDto> CancelAppointmentAsync(string shopperKey, long bookingId, CancellationToken ct)
    {
        var clientId = await _clients.FindClientIdAsync(shopperKey, ct) ?? throw NotYours();
        var cancelKey = $"appt:{bookingId}";
        var done = new StudioCancelDto(bookingId, "cancelled");

        var local = await _db.StudioBookings.FirstOrDefaultAsync(b =>
            b.ShopperKey == shopperKey && b.Kind == StudioBookingKind.Appointment && b.MindbodyBookingId == bookingId, ct);

        DateTimeOffset start;
        if (local != null)
            start = new DateTimeOffset(DateTime.SpecifyKind(local.StartUtc, DateTimeKind.Utc));
        else if (await CancelledBeforeAsync(cancelKey, shopperKey, ct))
            return done;
        else
        {
            if (bookingId is <= 0 or > int.MaxValue) throw NotYours();
            var found = await FindOwnAppointmentAsync(clientId, bookingId, ct) ?? throw NotYours();
            start = found.StartDateTime ?? throw NotYours();
        }

        if (start <= _clock.UtcNow)
            throw StudioException.Conflict("booking_started", "This booking has already started and can no longer be cancelled.");

        await RunCancelAsync(cancelKey, shopperKey, c => AppointmentGoneAsync(clientId, bookingId, start, c), async c =>
        {
            await _gateway.CallAsync((token, cc) => _gateway.Client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: cc), c);
        }, ct);

        await DropBookingAsync(local);
        return done;
    }

    private async Task<Appointment?> FindOwnAppointmentAsync(string clientId, long bookingId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var (items, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = new[] { (int)bookingId },
                RequestStartDate = now.AddDays(-1),
                RequestEndDate = now.AddDays(400),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Appointments,
            r => r.PaginationResponse,
            ct);
        var found = items.FirstOrDefault(a => a.Id == bookingId && a.ClientId == clientId
            && a.Status != StatusEnum.Cancelled && a.Status != StatusEnum.LateCancelled);
        if (found == null && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be looked up right now.");
        return found;
    }

    private async Task<bool> AppointmentGoneAsync(string clientId, long bookingId, DateTimeOffset start, CancellationToken ct)
    {
        var (items, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = new[] { (int)bookingId },
                RequestStartDate = start.AddDays(-1),
                RequestEndDate = start.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Appointments,
            r => r.PaginationResponse,
            ct);
        var present = items.Any(a => a.Id == bookingId && a.Status != StatusEnum.Cancelled && a.Status != StatusEnum.LateCancelled);
        if (!present && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be checked right now.");
        return !present;
    }

    // ------------------------------------------------------------ claim store

    /// <summary>
    /// claim (our own store, primary key) -> Mindbody call -> settle. A second caller finds the claim and waits for
    /// the first to settle, or, once it has gone stale, settles it with Mindbody itself.
    /// </summary>
    private async Task RunCancelAsync(string cancelKey, string shopperKey, Func<CancellationToken, Task<bool>> isGone,
        Func<CancellationToken, Task> remove, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow().AddSeconds(10);
        while (true)
        {
            var claim = new StudioCancellation
            {
                CancelKey = cancelKey,
                ShopperKey = shopperKey,
                CreatedUtc = _time.GetUtcNow().UtcDateTime,
            };
            _db.StudioCancellations.Add(claim);
            Exception? error;
            try
            {
                await _db.SaveChangesAsync(ct);
                break;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                error = ex;
            }

            var other = await _db.StudioCancellations.AsNoTracking().FirstOrDefaultAsync(c => c.CancelKey == cancelKey, ct);
            if (other == null) throw error!;
            if (other.ShopperKey != shopperKey) throw NotYours();

            if (await isGone(ct)) return; // already cancelled: repeating a cancel is a success

            if (_time.GetUtcNow().UtcDateTime - other.CreatedUtc > StudioClientService.StaleClaim)
            {
                await ReleaseAsync(cancelKey);
                continue;
            }
            if (_time.GetUtcNow() >= deadline)
                throw StudioException.Conflict("cancel_in_progress", "This booking is already being cancelled. Try again in a moment.");
            await Task.Delay(500, ct);
        }

        try
        {
            await remove(ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            bool gone;
            try { gone = await isGone(ct); }
            catch (StudioException)
            {
                _logger.LogError("Cancel outcome unknown and the re-read failed; claim kept");
                throw new StudioException(424, "outcome_unknown",
                    "We could not confirm whether the booking was cancelled. Try again in a minute.", true, ex);
            }
            if (gone) return;
            await ReleaseAsync(cancelKey);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(cancelKey);
            throw;
        }
    }

    private async Task<bool> CancelledBeforeAsync(string cancelKey, string shopperKey, CancellationToken ct) =>
        await _db.StudioCancellations.AsNoTracking().AnyAsync(c => c.CancelKey == cancelKey && c.ShopperKey == shopperKey, ct);

    private async Task ReleaseAsync(string cancelKey)
    {
        var row = await _db.StudioCancellations.FirstOrDefaultAsync(c => c.CancelKey == cancelKey);
        if (row == null) return;
        _db.StudioCancellations.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
    }

    /// <summary>A cancelled booking's claim is dropped so the shopper can book the same thing again later.</summary>
    private async Task DropBookingAsync(StudioBooking? local)
    {
        if (local == null) return;
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == local.ClaimKey);
        if (row == null) return;
        _db.StudioBookings.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
    }

    private static StudioException NotYours() =>
        StudioException.NotFound("booking_not_found", "No such booking was found among your bookings.");
}
