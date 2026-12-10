using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

public record StudioClassBookingDto(long BookingId, int ClassId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioAppointmentBookingDto(long BookingId, int SessionTypeId, long StaffId, int LocationId,
    DateTimeOffset StartTime, DateTimeOffset EndTime);

/// <summary>
/// Features 3 and 6: booking a place in a class or a one-to-one session. Every write follows the same
/// order: validate against what the studio offers, claim in our own store (a primary key refuses the
/// second caller), call Mindbody, record the result. A repeat of a finished booking replays its answer.
/// </summary>
public class StudioBookingService
{
    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gateway;
    private readonly StudioClock _clock;
    private readonly StudioClassService _classes;
    private readonly StudioSlotService _slots;
    private readonly StudioClientService _clients;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookingService> _logger;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public StudioBookingService(CatalogContext db, MindbodyGateway gateway, StudioClock clock, StudioClassService classes,
        StudioSlotService slots, StudioClientService clients, TimeProvider time, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gateway = gateway;
        _clock = clock;
        _classes = classes;
        _slots = slots;
        _clients = clients;
        _time = time;
        _logger = logger;
    }

    // ---------------------------------------------------------------- classes

    /// <param name="admin">An administrator booking for <paramref name="shopperKey"/>: an existing studio client only.</param>
    public async Task<JsonElement> BookClassAsync(string shopperKey, int classId, bool admin,
        int? homeLocationId, StudioProfile? profile, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var now = _clock.UtcNow;

        // The class must be one this caller may be placed in.
        var cls = await _classes.FindAsync(classId, ct);
        if (cls == null || cls.IsCanceled == true || cls.StartDateTime is null || cls.EndDateTime is null
            || StudioClock.FromProvider(cls.StartDateTime.Value, zone) <= now)
            throw StudioException.NotFound("class_not_found", admin
                ? $"Class {classId} is not in the timetable."
                : $"Class {classId} is not a class you can attend.");
        if (StudioClassService.IsFull(cls))
            throw StudioException.Conflict("class_full", "The class is full.");
        if (!admin && !StudioClassService.IsOfferedToShoppers(cls, now, zone))
            throw StudioException.NotFound("class_not_found", $"Class {classId} is not a class you can attend.");
        if (admin && !StudioClassService.IsOpenToStaff(cls, now, zone))
            throw StudioException.NotFound("class_not_found", $"Class {classId} is not in the timetable.");

        string clientId;
        if (admin)
            clientId = await _clients.FindClientIdAsync(shopperKey, ct)
                ?? throw StudioException.Unprocessable("no_studio_client",
                    "That shopper has no studio client record yet; they create it with their first booking.");
        else
            clientId = await _clients.EnsureClientAsync(shopperKey, homeLocationId, profile, ct);

        var classStart = StudioClock.FromProvider(cls.StartDateTime.Value, zone);
        var classEnd = StudioClock.FromProvider(cls.EndDateTime.Value, zone);
        var dto = new StudioClassBookingDto(0, classId, classStart, classEnd);

        var key = Hash($"class:{shopperKey}:{classId}");
        var claim = NewClaim(key, shopperKey, StudioBookingKind.Class, classStart, classEnd);
        claim.ClassId = classId;

        var replay = await ClaimOrReplayAsync(claim, ct, async () =>
        {
            var visit = await FindVisitAsync(clientId, classId, classStart, ct);
            return visit?.Id is { } id ? JsonSerializer.Serialize(dto with { BookingId = id }, Json) : null;
        });
        if (replay != null) return replay.Value;

        long bookingId;
        try
        {
            var response = await _gateway.CallAsync((token, c) => _gateway.Client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
                }, cancellationToken: c), ct);
            bookingId = response.Visit?.Id
                ?? throw new StudioException(424, "studio_unreadable", "The studio did not confirm the booking.", outcomeUnknown: true);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: look it up (client + class) before answering.
            var visit = await ReReadAsync(claim, () => FindVisitAsync(clientId, classId, classStart, ct));
            if (visit?.Id is not { } found) throw await UnsettledAsync(claim, visit != null, ex);
            bookingId = found;
        }
        catch (StudioException)
        {
            await ReleaseAsync(key);
            throw;
        }

        return await ConfirmAsync(key, bookingId, dto with { BookingId = bookingId });
    }

    private async Task<Visit?> FindVisitAsync(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        var (visits, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = classStart.AddDays(-1),
                RequestEndDate = classStart.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Visits,
            r => r.PaginationResponse,
            ct);
        var visit = visits.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true);
        if (visit == null && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be checked right now.");
        return visit;
    }

    // ----------------------------------------------------------- appointments

    public async Task<JsonElement> BookAppointmentAsync(string shopperKey, int sessionTypeId, int locationId, long staffId,
        DateTimeOffset start, int? homeLocationId, StudioProfile? profile, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        if (start <= _clock.UtcNow)
            throw StudioException.BadRequest("time_in_past", "The session must start in the future.");
        start = StudioClock.ToStudio(start, zone);

        var type = await _slots.FindSessionTypeAsync(sessionTypeId, ct)
            ?? throw StudioException.NotFound("session_type_not_found",
                $"Session type {sessionTypeId} is not an appointment session type the studio offers.");

        // The (session type, trainer, location, start) must be a bookable item right now.
        var wall = StudioClock.ToStudio(start, zone).DateTime;
        var (items, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStaffIds = new[] { staffId },
                RequestStartDate = StudioClock.FromWallClock(wall.Date, zone),
                RequestEndDate = StudioClock.FromWallClock(wall.Date.AddDays(1), zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Availabilities,
            r => r.PaginationResponse,
            ct);
        var bookable = items.Any(a => a.Staff?.Id == staffId && a.Location?.Id == locationId
            && a.StartDateTime is { } s && a.BookableEndDateTime is { } e
            && s.DateTime <= wall && wall <= e.DateTime);
        if (!bookable)
        {
            if (cut) throw new StudioException(424, "studio_unavailable", "Availability could not be checked right now.");
            throw StudioException.Conflict("time_not_bookable", "That trainer is not bookable at that time.");
        }

        var clientId = await _clients.EnsureClientAsync(shopperKey, homeLocationId, profile, ct);

        var length = type.DefaultTimeLength ?? type.StaffTimeLength ?? 0;
        var plannedEnd = start.AddMinutes(length);
        var dto = new StudioAppointmentBookingDto(0, sessionTypeId, staffId, locationId,
            StudioClock.ToStudio(start, zone), StudioClock.ToStudio(plannedEnd, zone));

        var key = Hash($"appt:{shopperKey}:{sessionTypeId}:{staffId}:{start.UtcTicks}");
        var claim = NewClaim(key, shopperKey, StudioBookingKind.Appointment, start, plannedEnd);

        var replay = await ClaimOrReplayAsync(claim, ct, async () =>
        {
            var found = await FindAppointmentAsync(clientId, staffId, sessionTypeId, start, zone, ct);
            return found?.Id is { } id ? JsonSerializer.Serialize(dto with { BookingId = id }, Json) : null;
        });
        if (replay != null) return replay.Value;

        long bookingId;
        DateTimeOffset end = plannedEnd;
        try
        {
            var response = await _gateway.CallAsync((token, c) => _gateway.Client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        StartDateTime = start,
                        ApplyPayment = false,
                    },
                }, cancellationToken: c), ct);
            bookingId = response.Appointment?.Id
                ?? throw new StudioException(424, "studio_unreadable", "The studio did not confirm the booking.", outcomeUnknown: true);
            if (response.Appointment.EndDateTime is { } e) end = StudioClock.FromProvider(e, zone);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var found = await ReReadAsync(claim, () => FindAppointmentAsync(clientId, staffId, sessionTypeId, start, zone, ct));
            if (found?.Id is not { } id) throw await UnsettledAsync(claim, found != null, ex);
            bookingId = id;
            if (found.EndDateTime is { } e) end = StudioClock.FromProvider(e, zone);
        }
        catch (StudioException)
        {
            await ReleaseAsync(key);
            throw;
        }

        return await ConfirmAsync(key, bookingId,
            dto with { BookingId = bookingId, EndTime = StudioClock.ToStudio(end, zone) });
    }

    private async Task<Appointment?> FindAppointmentAsync(string clientId, long staffId, int sessionTypeId,
        DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var (items, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStaffIds = new[] { staffId },
                RequestStartDate = start.AddDays(-1),
                RequestEndDate = start.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Appointments,
            r => r.PaginationResponse,
            ct);
        var found = items.FirstOrDefault(a => a.SessionTypeId == sessionTypeId
            && a.StartDateTime is { } s && StudioClock.FromProvider(s, zone).UtcTicks == start.UtcTicks
            && a.Status != StatusEnum.Cancelled && a.Status != StatusEnum.LateCancelled);
        if (found == null && cut)
            throw new StudioException(424, "studio_unavailable", "The booking could not be checked right now.");
        return found;
    }

    // ------------------------------------------------------------ claim store

    private StudioBooking NewClaim(string key, string shopperKey, StudioBookingKind kind, DateTimeOffset start, DateTimeOffset end) => new()
    {
        ClaimKey = key,
        ShopperKey = shopperKey,
        Kind = kind,
        State = StudioBookingState.Pending,
        StartUtc = start.UtcDateTime,
        EndUtc = end.UtcDateTime,
        CreatedUtc = _time.GetUtcNow().UtcDateTime,
    };

    /// <summary>
    /// Takes the claim (insert; the primary key refuses a second one). Returns null when this caller owns it and
    /// must call Mindbody, or the stored answer when the booking was already made. <paramref name="reconcile"/>
    /// asks Mindbody whether a claim left pending by a crashed attempt actually booked, returning the answer to replay.
    /// </summary>
    private async Task<JsonElement?> ClaimOrReplayAsync(StudioBooking claim, CancellationToken ct, Func<Task<string?>> reconcile)
    {
        var deadline = _time.GetUtcNow().AddSeconds(10);
        var first = true;
        while (true)
        {
            Exception? error = null;
            _db.StudioBookings.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return null;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                error = ex;
            }

            var other = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClaimKey == claim.ClaimKey, ct);
            if (other == null)
            {
                if (first) { first = false; continue; } // released between the two statements: claim again
                throw error!;
            }

            if (other.State == StudioBookingState.Confirmed && other.ResultJson != null)
                return JsonSerializer.Deserialize<JsonElement>(other.ResultJson);

            if (other.State == StudioBookingState.Pending
                && _time.GetUtcNow().UtcDateTime - other.CreatedUtc > StudioClientService.StaleClaim)
            {
                // The attempt that made this claim cannot still be running: settle it with Mindbody.
                var answer = await reconcile();
                if (answer != null)
                {
                    await ConfirmRawAsync(other.ClaimKey, answer);
                    return JsonSerializer.Deserialize<JsonElement>(answer);
                }
                await ReleaseAsync(other.ClaimKey);
                continue;
            }

            if (_time.GetUtcNow() >= deadline)
                throw StudioException.Conflict("booking_in_progress", "This booking is already being made. Try again in a moment.");
            await Task.Delay(500, ct);
        }
    }

    private async Task<JsonElement> ConfirmAsync(string key, long bookingId, object dto)
    {
        var json = JsonSerializer.Serialize(dto, Json);
        await ConfirmRawAsync(key, json, bookingId);
        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    private async Task ConfirmRawAsync(string key, string json, long? bookingId = null)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == key);
        if (row == null) return;
        row.State = StudioBookingState.Confirmed;
        row.ResultJson = json;
        row.MindbodyBookingId = bookingId ?? JsonSerializer.Deserialize<JsonElement>(json).GetProperty("bookingId").GetInt64();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(string key)
    {
        var row = await _db.StudioBookings.FirstOrDefaultAsync(b => b.ClaimKey == key && b.State == StudioBookingState.Pending);
        if (row == null) return;
        _db.StudioBookings.Remove(row);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
    }

    /// <summary>One re-read to settle an unknown outcome; null when it is not there, throws what the re-read throws.</summary>
    private async Task<T?> ReReadAsync<T>(StudioBooking claim, Func<Task<T?>> read) where T : class
    {
        try { return await read(); }
        catch (StudioException ex)
        {
            _logger.LogError("Booking outcome unknown and the re-read failed ({Code}); claim kept pending", ex.Code);
            throw new StudioException(424, "outcome_unknown",
                "We could not confirm whether the booking was made. Check your bookings, or try again in a minute.", true, ex);
        }
    }

    /// <summary>The re-read answered but found a booking without an id, or nothing: nothing was booked, so release the claim.</summary>
    private async Task<StudioException> UnsettledAsync(StudioBooking claim, bool foundWithoutId, StudioException original)
    {
        if (foundWithoutId)
            return new StudioException(424, "outcome_unknown", "We could not confirm the booking. Try again in a minute.", true, original);
        await ReleaseAsync(claim.ClaimKey);
        return original;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
