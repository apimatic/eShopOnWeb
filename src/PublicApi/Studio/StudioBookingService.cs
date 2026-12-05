using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Booking and cancelling. Every write follows: claim (a row insert or a conditional transition the store refuses a second
/// time) -> Mindbody call -> record the result on the claim. A second identical request waits for the first and answers with
/// the same result, so the mobile app can always safely send a request again.
/// </summary>
public class StudioBookingService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly StudioGateway _gateway;
    private readonly StudioClientService _clients;
    private readonly StudioCatalogService _catalog;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(AppIdentityDbContext db, UserManager<ApplicationUser> users, StudioGateway gateway, StudioClientService clients,
        StudioCatalogService catalog, SiteClock clock, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _users = users;
        _gateway = gateway;
        _clients = clients;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    // ================================================================ claims

    private sealed record Claim(StudioBooking Row, bool Owned, bool Reconcile);

    private async Task<StudioBooking?> ReadAsync(string userName, string kind, string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.ReferenceKey == key, ct);
    }

    /// <summary>
    /// Takes the claim for a booking. Owned=false means a settled booking already exists (answer with it).
    /// A second concurrent caller waits for the first to settle.
    /// </summary>
    private async Task<Claim> ClaimAsync(string userName, string kind, string key, string clientId, DateTime? startsUtc, DateTime? endsUtc, CancellationToken ct)
    {
        for (var round = 0; round < 5; round++)
        {
            var row = await ReadAsync(userName, kind, key, ct);
            if (row is null)
            {
                var fresh = new StudioBooking { UserName = userName, Kind = kind, ReferenceKey = key, ClientId = clientId, StartsAtUtc = startsUtc, EndsAtUtc = endsUtc, Status = StudioBooking.Claimed };
                _db.ChangeTracker.Clear();
                _db.StudioBookings.Add(fresh);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return new Claim(fresh, true, false);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    _db.ChangeTracker.Clear();
                    continue;   // somebody else holds it: wait for their result below
                }
            }

            if (row.Status == StudioBooking.Booked) return new Claim(row, false, false);

            if (row.Status == StudioBooking.Cancelled)
            {
                // Booked and cancelled before; booking again re-claims the same row.
                var taken = await TransitionAsync(userName, kind, key, StudioBooking.Cancelled, StudioBooking.Claimed, ct, b =>
                {
                    b.ClientId = clientId; b.StartsAtUtc = startsUtc; b.EndsAtUtc = endsUtc; b.ExternalId = Guid.NewGuid();
                });
                if (taken is not null) return new Claim(taken, true, false);
                continue;
            }

            // Claimed or Cancelling by another caller.
            if (DateTime.UtcNow - row.UpdatedUtc > StaleClaim && row.Status == StudioBooking.Claimed)
            {
                var taken = await TransitionAsync(userName, kind, key, StudioBooking.Claimed, StudioBooking.Claimed, ct, _ => { });
                if (taken is not null) return new Claim(taken, true, true);   // the first owner died: check the studio before writing again
                continue;
            }
            var settled = await WaitSettledAsync(userName, kind, key, row.Status, ct);
            if (settled is not null && settled.Status == row.Status)
                throw StudioException.Conflict("This booking is already being processed; try again shortly.");
        }
        throw StudioException.Conflict("This booking is already being processed; try again shortly.");
    }

    private async Task<StudioBooking?> WaitSettledAsync(string userName, string kind, string key, string whileStatus, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var row = await ReadAsync(userName, kind, key, ct);
            if (row is null || row.Status != whileStatus || DateTime.UtcNow >= until) return row;
            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>Atomic status change: the version token refuses the loser when two callers race. Returns null when lost.</summary>
    private async Task<StudioBooking?> TransitionAsync(string userName, string kind, string key, string from, string to, CancellationToken ct, Action<StudioBooking> change)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.ReferenceKey == key, ct);
        if (row is null || row.Status != from) return null;
        row.Status = to;
        row.UpdatedUtc = DateTime.UtcNow;
        row.Version = Guid.NewGuid();
        change(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return null;
        }
    }

    private async Task SettleBookedAsync(StudioBooking claim, long bookingId, bool paid)
    {
        var row = await TransitionAsync(claim.UserName, claim.Kind, claim.ReferenceKey, StudioBooking.Claimed, StudioBooking.Booked, CancellationToken.None,
            b => { b.BookingId = bookingId.ToString(CultureInfo.InvariantCulture); b.Paid = paid; });
        if (row is null) throw new InvalidOperationException("The booking claim was lost before its result could be recorded.");
        claim.Status = row.Status; claim.BookingId = row.BookingId; claim.Paid = row.Paid;
    }

    /// <summary>Gives the claim back after a refusal: a booking that never existed is deleted, a cancelled one goes back to Cancelled.</summary>
    private async Task ReleaseAsync(StudioBooking claim)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.UserName == claim.UserName && b.Kind == claim.Kind && b.ReferenceKey == claim.ReferenceKey && b.Status == StudioBooking.Claimed);
            if (row is null) return;
            if (row.BookingId is not null) { row.Status = StudioBooking.Cancelled; row.Version = Guid.NewGuid(); row.UpdatedUtc = DateTime.UtcNow; }
            else _db.StudioBookings.Remove(row);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the booking claim for {UserName}", claim.UserName);
        }
    }

    private async Task<StudioBookingResponse> ToResponseAsync(StudioBooking row, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        DateTimeOffset? Local(DateTime? utc) => utc is null ? null : TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc)), zone);
        return new StudioBookingResponse
        {
            BookingId = long.Parse(row.BookingId!, CultureInfo.InvariantCulture),
            Kind = row.Kind,
            ClassId = row.Kind == StudioBooking.ClassKind ? int.Parse(row.ReferenceKey, CultureInfo.InvariantCulture) : null,
            SessionTypeId = row.Kind == StudioBooking.AppointmentKind ? int.Parse(row.ReferenceKey.Split('|')[0], CultureInfo.InvariantCulture) : null,
            StartTime = Local(row.StartsAtUtc),
            EndTime = Local(row.EndsAtUtc),
            Paid = row.Paid,
            Status = row.Status,
        };
    }

    // ================================================================ class booking

    /// <param name="userName">The shopper being booked (the caller, or the shopper an operator books for).</param>
    /// <param name="operatorView">Operator booking: any class on the timetable, read with the staff token.</param>
    public async Task<StudioBookingResponse> BookClassAsync(string userName, int? classId, StudioClientDetails? details, bool operatorView, CancellationToken ct)
    {
        if (classId is null) throw StudioException.BadRequest("'classId' is required.");
        var client = await _clients.EnsureClientAsync(userName, details, ct);
        var zone = await _clock.ZoneAsync(ct);

        var claim = await ClaimAsync(userName, StudioBooking.ClassKind, classId.Value.ToString(CultureInfo.InvariantCulture), client.ClientId!, null, null, ct);
        if (!claim.Owned) return await ToResponseAsync(claim.Row, ct);

        try
        {
            var cls = await _catalog.FindClassAsync(classId.Value, operatorView, ct)
                ?? throw StudioException.NotFound($"Class {classId} was not found.");
            if (cls.StartDateTime is null) throw StudioException.NotFound($"Class {classId} was not found.");
            var start = SiteClock.FromWall(zone, cls.StartDateTime.Value);
            var end = SiteClock.FromWall(zone, cls.EndDateTime ?? cls.StartDateTime.Value);
            if (cls.IsCanceled == true) throw StudioException.Conflict("The class has been cancelled.");
            if (!StudioCatalogService.IsClassSchedule(cls)) throw StudioException.Conflict("That is not a bookable class.");
            if (!operatorView && !StudioCatalogService.IsShopperBookable(cls)) throw StudioException.Conflict("The class is not open for booking.");
            if (start <= DateTimeOffset.UtcNow) throw StudioException.Conflict("The class has already started.");
            if (cls.MaxCapacity is int max && cls.TotalBooked is int booked && booked >= max) throw StudioException.Conflict("The class is full.");

            claim.Row.StartsAtUtc = start.UtcDateTime;
            claim.Row.EndsAtUtc = end.UtcDateTime;
            await TransitionAsync(userName, StudioBooking.ClassKind, claim.Row.ReferenceKey, StudioBooking.Claimed, StudioBooking.Claimed, CancellationToken.None,
                b => { b.StartsAtUtc = start.UtcDateTime; b.EndsAtUtc = end.UtcDateTime; });

            VisitWithWaitlistInfo? visit = null;
            long? visitId = null;
            bool paid = false;
            if (claim.Reconcile) visit = await FindClassVisitAsync(client.ClientId!, classId.Value, start, ct);
            if (visit is null)
            {
                try
                {
                    var response = await _gateway.AddClientToClassAsync(client.ClientId!, classId.Value, ct);
                    visitId = response.Visit?.Id;
                    paid = response.Visit?.ServiceId is not null;
                }
                catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status == HttpStatusCode.Conflict)
                {
                    // Unknown outcome, or "already booked": the studio may already hold this booking. Look before deciding.
                    visit = await FindClassVisitAsync(client.ClientId!, classId.Value, start, CancellationToken.None);
                    if (visit is null) throw;
                }
            }
            if (visit is not null) { visitId = visit.Id; paid = visit.ServiceId is not null; }
            visitId ??= (await FindClassVisitAsync(client.ClientId!, classId.Value, start, ct))?.Id;
            if (visitId is null) throw new StudioException(HttpStatusCode.BadGateway, "The studio did not confirm the booking.");

            await SettleBookedAsync(claim.Row, visitId.Value, paid);
            _logger.LogInformation("Class booking {BookingId} for {UserName} class {ClassId}", visitId, userName, classId);
            return await ToResponseAsync(await ReadAsync(userName, StudioBooking.ClassKind, claim.Row.ReferenceKey, CancellationToken.None) ?? claim.Row, ct);
        }
        catch
        {
            await ReleaseAsync(claim.Row);
            throw;
        }
    }

    private async Task<VisitWithWaitlistInfo?> FindClassVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var visits = await _gateway.ClientScheduleAsync(clientId, classStart.AddDays(-1), classStart.AddDays(1), ct);
        return visits.Items.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id is not null);
    }

    // ================================================================ appointment booking

    public async Task<StudioBookingResponse> BookAppointmentAsync(string userName, int? sessionTypeId, DateTimeOffset? startTime, long? staffId, StudioClientDetails? details, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (startTime is null) throw StudioException.BadRequest("'startTime' is required (ISO-8601 with a UTC offset).");
        var type = await _catalog.RequireAppointmentTypeAsync(sessionTypeId, ct);
        var client = await _clients.EnsureClientAsync(userName, details, ct);
        var zone = await _clock.ZoneAsync(ct);

        var startUtc = startTime.Value.UtcDateTime;
        var wall = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), zone);
        var key = $"{sessionTypeId}|{startUtc:yyyyMMddHHmm}";
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);

        var claim = await ClaimAsync(userName, StudioBooking.AppointmentKind, key, client.ClientId!, startUtc, startUtc + length, ct);
        if (!claim.Owned) return await ToResponseAsync(claim.Row, ct);

        try
        {
            if (startUtc <= DateTime.UtcNow) throw StudioException.Conflict("That time has already passed.");

            Appointment? appointment = null;
            if (claim.Reconcile) appointment = await FindAppointmentAsync(client.ClientId!, claim.Row.ExternalId, wall, ct);

            if (appointment is null)
            {
                var day = wall.Date;
                var items = await _gateway.BookableItemsAsync(sessionTypeId.Value, SiteClock.Offset(zone, day.AddDays(-1)), SiteClock.Offset(zone, day.AddDays(2)), ct);   // padded: the exact match is made on the wall clock below
                if (items.Truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "Trainer availability could not be read completely; try again.");
                var slot = items.Items
                    .Where(a => a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null)
                    .Where(a => staffId is null || a.Staff!.Id == staffId)
                    .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value).DateTime)
                    .OrderBy(a => a.Staff!.Id)
                    .FirstOrDefault()
                    ?? throw StudioException.Conflict("No trainer is free at that time.");

                try
                {
                    var response = await _gateway.AddAppointmentAsync(new AddAppointmentRequest
                    {
                        ClientId = client.ClientId!,
                        LocationId = slot.Location!.Id!.Value,
                        SessionTypeId = sessionTypeId,
                        StaffId = slot.Staff!.Id,
                        // AddAppointment reads the time as the studio wall clock and ignores any offset: send the wall clock itself.
                        StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero),
                        PartnerExternalId = claim.Row.ExternalId.ToString("N"),
                        SendEmail = false,
                    }, ct);
                    appointment = response.Appointment;
                }
                catch (StudioException ex) when (ex.OutcomeUnknown)
                {
                    appointment = await FindAppointmentAsync(client.ClientId!, claim.Row.ExternalId, wall, CancellationToken.None);
                    if (appointment is null) throw;
                }
            }
            if (appointment?.Id is null)
                appointment = await FindAppointmentAsync(client.ClientId!, claim.Row.ExternalId, wall, ct);
            if (appointment?.Id is null) throw new StudioException(HttpStatusCode.BadGateway, "The studio did not confirm the booking.");

            await SettleBookedAsync(claim.Row, appointment.Id.Value, paid: false);
            _logger.LogInformation("Appointment booking {BookingId} for {UserName} session type {SessionTypeId}", appointment.Id, userName, sessionTypeId);
            return await ToResponseAsync(await ReadAsync(userName, StudioBooking.AppointmentKind, key, CancellationToken.None) ?? claim.Row, ct);
        }
        catch
        {
            await ReleaseAsync(claim.Row);
            throw;
        }
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, Guid externalId, DateTime wall, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var all = await _gateway.StaffAppointmentsAsync(clientId, SiteClock.Offset(zone, wall.Date.AddDays(-1)), SiteClock.Offset(zone, wall.Date.AddDays(2)), ct);
        return all.Items.FirstOrDefault(a => a.PartnerExternalId == externalId.ToString("N") && a.Id is not null);
    }

    // ================================================================ cancel

    public Task<StudioCancelResponse> CancelClassAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBooking.ClassKind, bookingId, ct);

    public Task<StudioCancelResponse> CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, StudioBooking.AppointmentKind, bookingId, ct);

    private async Task<StudioCancelResponse> CancelAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var id = bookingId.ToString(CultureInfo.InvariantCulture);
        for (var round = 0; round < 5; round++)
        {
            _db.ChangeTracker.Clear();
            // Ownership: only a booking stored for the caller. Anyone else's (or an unknown) id is "not found".
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.UserName == userName && b.Kind == kind && b.BookingId == id, ct)
                ?? await AdoptFromStudioAsync(userName, kind, bookingId, ct)
                ?? throw StudioException.NotFound("Booking not found.");

            if (row.Status == StudioBooking.Cancelled) return new StudioCancelResponse { BookingId = bookingId };
            if (row.Status == StudioBooking.Cancelling)
            {
                var settled = await WaitSettledAsync(userName, kind, row.ReferenceKey, StudioBooking.Cancelling, ct);
                if (settled is { Status: StudioBooking.Cancelling }) throw StudioException.Conflict("This cancellation is already being processed; try again shortly.");
                continue;
            }
            if (row.Status != StudioBooking.Booked) throw StudioException.Conflict("This booking is still being made; try again shortly.");

            var claimed = await TransitionAsync(userName, kind, row.ReferenceKey, StudioBooking.Booked, StudioBooking.Cancelling, ct, _ => { });
            if (claimed is null) continue;   // lost the race: look again and answer with the winner's result

            try
            {
                if (claimed.StartsAtUtc is DateTime startsUtc && DateTime.SpecifyKind(startsUtc, DateTimeKind.Utc) <= DateTime.UtcNow)
                    throw StudioException.Conflict("The booking has already started and can no longer be cancelled.");
                if (kind == StudioBooking.ClassKind) await CancelClassVisitAsync(claimed, bookingId, ct);
                else await CancelAppointmentVisitAsync(claimed, bookingId, ct);
            }
            catch
            {
                await TransitionAsync(userName, kind, row.ReferenceKey, StudioBooking.Cancelling, StudioBooking.Booked, CancellationToken.None, _ => { });
                throw;
            }
            await TransitionAsync(userName, kind, row.ReferenceKey, StudioBooking.Cancelling, StudioBooking.Cancelled, CancellationToken.None, _ => { });
            _logger.LogInformation("{Kind} booking {BookingId} cancelled by {UserName}", kind, bookingId, userName);
            return new StudioCancelResponse { BookingId = bookingId };
        }
        throw StudioException.Conflict("This cancellation is already being processed; try again shortly.");
    }

    private async Task CancelClassVisitAsync(StudioBooking row, long visitId, CancellationToken ct)
    {
        var classId = int.Parse(row.ReferenceKey, CultureInfo.InvariantCulture);
        try
        {
            await _gateway.RemoveClientFromClassAsync(row.ClientId, classId, checked((int)visitId), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The answer never came: if the visit is gone from the client's schedule the cancel landed.
            var start = row.StartsAtUtc is DateTime s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)) : DateTimeOffset.UtcNow;
            var visits = await _gateway.ClientScheduleAsync(row.ClientId, start.AddDays(-1), start.AddDays(1), CancellationToken.None);
            if (visits.Items.Any(v => v.Id == visitId && v.LateCancelled != true)) throw;
        }
    }

    private async Task CancelAppointmentVisitAsync(StudioBooking row, long appointmentId, CancellationToken ct)
    {
        try
        {
            await _gateway.CancelAppointmentAsync(appointmentId, ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            if (!await IsAppointmentCancelledAsync(row, appointmentId, CancellationToken.None)) throw;
            return;
        }
        if (!await IsAppointmentCancelledAsync(row, appointmentId, ct))
            throw StudioException.Conflict("The studio did not cancel the appointment.");
    }

    private async Task<bool> IsAppointmentCancelledAsync(StudioBooking row, long appointmentId, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var start = row.StartsAtUtc is DateTime s ? new DateTimeOffset(DateTime.SpecifyKind(s, DateTimeKind.Utc)) : DateTimeOffset.UtcNow;
        var all = await _gateway.StaffAppointmentsAsync(row.ClientId, TimeZoneInfo.ConvertTime(start.AddDays(-1), zone), TimeZoneInfo.ConvertTime(start.AddDays(2), zone), ct);
        var found = all.Items.FirstOrDefault(a => a.Id == appointmentId);
        // A cancelled appointment may be absent from the list, or listed as cancelled.
        return found is null || found.Status == MindbodyPublicApi.Models.Enums.Status.Cancelled || found.Status == MindbodyPublicApi.Models.Enums.Status.LateCancelled;
    }

    /// <summary>
    /// A booking made before this application stored it (or lost its row) is still the caller's if it is on their own studio
    /// schedule. Adopt it so the cancel works; anything else is not theirs.
    /// </summary>
    private async Task<StudioBooking?> AdoptFromStudioAsync(string userName, string kind, long bookingId, CancellationToken ct)
    {
        var client = await _clients.FindCreatedAsync(userName, ct);
        if (client is null) return null;
        var zone = await _clock.ZoneAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var visits = await _gateway.ClientScheduleAsync(client.ClientId!, now.AddDays(-1), now.AddDays(400), ct);
        // A class booking id is the visit id; an appointment booking id is the appointment id.
        var visit = visits.Items.FirstOrDefault(v => kind == StudioBooking.ClassKind ? (v.Id == bookingId && v.ClassId is not null) : v.AppointmentId == bookingId);
        if (visit is null) return null;

        var key = kind == StudioBooking.ClassKind
            ? visit.ClassId!.Value.ToString(CultureInfo.InvariantCulture)
            : $"{visit.AppointmentId}|adopted";
        var adopted = new StudioBooking
        {
            UserName = userName, Kind = kind, ReferenceKey = key, ClientId = client.ClientId!, Status = StudioBooking.Booked,
            BookingId = bookingId.ToString(CultureInfo.InvariantCulture), Paid = visit.ServiceId is not null,
            StartsAtUtc = visit.StartDateTime is null ? null : SiteClock.FromWall(zone, visit.StartDateTime.Value).UtcDateTime,
            EndsAtUtc = visit.EndDateTime is null ? null : SiteClock.FromWall(zone, visit.EndDateTime.Value).UtcDateTime,
        };
        _db.ChangeTracker.Clear();
        _db.StudioBookings.Add(adopted);
        try
        {
            await _db.SaveChangesAsync(ct);
            return adopted;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            return await ReadAsync(userName, kind, key, ct);
        }
    }
}
